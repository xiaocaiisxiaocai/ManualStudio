using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Publication;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.AI;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>One review session: changes/risks/evidence beside the exact prepared files, then one final approval.</summary>
public sealed partial class ReviewWorkspaceViewModel(AppServices services) : ViewModelBase, IUnsavedWork, IActivatable
{
    private Guid? _packageId;
    private string _notesSnapshot = NotesSnapshotOf("", "", "");

    /// <summary>Notes typed but not yet attached to a decision would be lost when the review page is replaced.</summary>
    public bool HasUnsavedChanges => NotesSnapshot() != _notesSnapshot;

    public bool CanSave => false;

    public Task<bool> TrySavePendingAsync() => Task.FromResult(false);

    /// <summary>Called when the user chooses to leave despite the unsaved notes; they really are dropped.</summary>
    public void DiscardPending() => ClearNotes();

    /// <summary>Returning to the page from the sidebar shows the current state of the opened package, not a stale copy.</summary>
    public void Activate()
    {
        if (_packageId is Guid id)
            _ = LoadAsync(id);
    }

    private string NotesSnapshot() => NotesSnapshotOf(DecisionNote, EditedDescription, VisualNote);

    private static string NotesSnapshotOf(string decision, string edited, string visual) =>
        string.Join('\u0001', decision, edited, visual);

    /// <summary>Drops notes that belonged to a previous package or were just submitted.</summary>
    private void ClearNotes()
    {
        DecisionNote = "";
        EditedDescription = "";
        VisualNote = "";
        _notesSnapshot = NotesSnapshot();
    }

    public ObservableCollection<ReviewOperationDto> Operations { get; } = [];
    public ObservableCollection<ReviewArtifactDto> Artifacts { get; } = [];
    public ObservableCollection<string> Issues { get; } = [];
    public ObservableCollection<Guid> AcceptedOperationIds { get; } = [];
    public ObservableCollection<string> Checklist { get; } = [];
    public ObservableCollection<string> PrecheckLines { get; } = [];

    /// <summary>All operations of the package; Operations is the (possibly focused) visible subset.</summary>
    private List<ReviewOperationDto> _allOperations = [];

    [ObservableProperty] public partial ReviewPackageDto? Package { get; set; }

    /// <summary>
    /// Risk-focused view: the list shows only what a person must decide (high risk, pending confirmations, unresolved
    /// proposals); accepted and auto-accepted items stay available through the toggle instead of noise.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FocusSummary))]
    public partial bool ShowAllOperations { get; set; }

    /// <summary>The newest publication attempt of this package, used to offer recovery after a failure or restart.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRecoverPublication), nameof(RecoverySummary))]
    public partial PublicationAttemptDto? PublicationAttempt { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "从「制册任务」页准备并打开审核包。";
    [ObservableProperty] public partial string VisualMethod { get; set; } = "Word 逐页检查";
    [ObservableProperty] public partial string VisualNote { get; set; } = "";
    [ObservableProperty] public partial string PublicationPath { get; set; } = "";
    [ObservableProperty] public partial string DecisionNote { get; set; } = "";
    [ObservableProperty] public partial string EditedDescription { get; set; } = "";
    [ObservableProperty] public partial bool HasUnappliedDecisions { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }

    public bool HasPackage => Package is not null;
    public bool CanVisualCheck => Package is { VisualQaAvailable: false, Status: ReviewPackageStatus.Ready };
    public bool CanApprove => Package is { VisualQaAvailable: true, Status: ReviewPackageStatus.Ready };
    /// <summary>
    /// Enabled by the server's "a rejected/edited decision is not materialised yet" flag, not by the presence of high-risk
    /// items: a rejected low-risk description also needs the rebuild step.
    /// </summary>
    public bool CanApplyDecisions => Package is { Status: ReviewPackageStatus.Ready } && HasUnappliedDecisions;
    public bool CanRequestRevision => Package is { Status: ReviewPackageStatus.Ready };
    public bool CanRecoverPublication => PublicationAttempt is
        { Status: PublicationAttemptStatus.RecoveryRequired or PublicationAttemptStatus.DbCommitted or PublicationAttemptStatus.Staged };
    public string RecoverySummary => PublicationAttempt is not { } attempt
        ? ""
        : $"发布记录 {attempt.Id.ToString("N")[..8]}：{AttemptStatusName(attempt.Status)}，"
          + $"文件 {attempt.Artifacts.Count(a => a.State == PublicationArtifactState.Completed)}/{attempt.Artifacts.Count} 完成"
          + (attempt.LastError is { Length: > 0 } error ? $"；{error}" : "");
    public string RiskSummary => Package is null ? ""
        : $"操作 {Operations.Count}/{_allOperations.Count} 项 · 需人工决定 {_allOperations.Count(NeedsHumanDecision)} 项 · 已接受 {AcceptedOperationIds.Count} 项";

    public string FocusSummary
    {
        get
        {
            var pending = _allOperations.Count(NeedsHumanDecision);
            var high = _allOperations.Count(o => !o.CanBatchAccept
                && o.Status is OperationReviewStatus.NeedsReview or OperationReviewStatus.Proposed);
            var pendingConfirmations = _allOperations.Count(o =>
                o.Kind == ChangeOperationKind.ResolveIssue && o.Status == OperationReviewStatus.NeedsReview);
            return ShowAllOperations
                ? $"显示全部 {_allOperations.Count} 项。"
                : $"聚焦模式：隐藏了 {_allOperations.Count - Operations.Count} 项已接受/低风险项；需人工决定 {pending} 项（高风险 {high}、待确认 {pendingConfirmations}）。";
        }
    }

    /// <summary>Operations a person must still decide: unresolved proposals that are not plain low-risk noise.</summary>
    private static bool NeedsHumanDecision(ReviewOperationDto o) =>
        o.Status is OperationReviewStatus.NeedsReview or OperationReviewStatus.Proposed
        && (!o.CanBatchAccept || o.Kind == ChangeOperationKind.ResolveIssue);

    // ---------- AI 协作：待确认建议与单模块就地改写 ----------
    public ObservableCollection<string> Suggestions { get; } = [];
    private readonly List<PendingAnswerSuggestion> _suggestions = [];
    private DraftRevisionDto? _draft;

    [ObservableProperty] public partial string SuggestionTargetTitle { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RewriteTargetTitle))]
    public partial ReviewOperationDto? RewriteTarget { get; set; }
    [ObservableProperty] public partial string RewriteInstruction { get; set; } = "";

    public string RewriteTargetTitle => RewriteTarget is { } op ? $"目标模块：{op.Title}" : "";

    private async Task<DraftRevisionDto?> LoadDraftAsync()
    {
        if (Package is null) return null;
        if (_draft is { } cached && cached.Id == Package.DraftRevisionId) return cached;
        var loaded = await services.DraftBuilds.LoadAsync(Package.DraftRevisionId);
        if (!loaded.IsSuccess) { Status = loaded.Message ?? "读取草稿失败。"; return null; }
        _draft = loaded.Value!;
        return _draft;
    }

    private static DraftNodeDto? FindNode(IReadOnlyList<DraftNodeDto> nodes, Guid nodeKey)
    {
        foreach (var node in nodes)
        {
            if (node.NodeKey == nodeKey) return node;
            var child = FindNode(node.Children, nodeKey);
            if (child is not null) return child;
        }
        return null;
    }

    /// <summary>
    /// AI pre-fills best-guess answers (with their basis) for the pending texts of one node: the person verifies instead
    /// of writing. Anything the model cannot support stays marked 「無依據」.
    /// </summary>
    [RelayCommand]
    private async Task SuggestAnswersAsync(ReviewOperationDto? operation)
    {
        if (operation?.NodeKey is not Guid nodeKey || Package is null) { Status = "该操作没有可建议的章节。"; return; }
        IsBusy = true;
        try
        {
            var draft = await LoadDraftAsync();
            if (draft is null) return;
            var node = FindNode(draft.Document.Roots, nodeKey);
            if (node?.Content is not { } content) { Status = "草稿中没有该章节内容。"; return; }
            var pendingTexts = content.Blocks.SelectMany(b => b.Texts())
                .Where(t => t.Contains("【待確認】", StringComparison.Ordinal)
                            || t.Contains("【待确认】", StringComparison.Ordinal)).ToList();
            if (pendingTexts.Count == 0) { Status = "该章节没有待确认标记。"; return; }
            var suggestions = await services.Ai.SuggestPendingAnswersAsync(draft.Document.TargetMachineId,
                content.Key, pendingTexts);
            Suggestions.Clear();
            _suggestions.Clear();
            foreach (var suggestion in suggestions)
            {
                _suggestions.Add(suggestion);
                Suggestions.Add($"【原文】{suggestion.Pending}\n【建议】{suggestion.Answer}\n【依据】{suggestion.Basis}");
            }
            SuggestionTargetTitle = content.Title;
            Status = Suggestions.Count == 0
                ? "模型没有返回建议；待确认内容仍需人工核实。"
                : $"已生成 {Suggestions.Count} 条建议；核对后点「采纳建议」，再对该待确认项执行「修改后接受」。";
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            Status = "AI 建议不可用：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    /// <summary>Adoption fills the reviewer's own confirm box; the decision stays a recorded human action.</summary>
    [RelayCommand]
    private void AdoptSuggestion()
    {
        var supported = _suggestions.Where(s => !s.Answer.StartsWith("無依據", StringComparison.Ordinal)).ToList();
        if (supported.Count == 0) { Status = "没有可采纳的建议（模型判定均无依据）。"; return; }
        EditedDescription = string.Join("\n", supported.Select(s => s.Answer));
        Status = "已把建议填入「修改后说明」；请核对后对该待确认项点击「修改后接受」。";
    }

    /// <summary>
    /// Conversational in-place rewrite of one module: only this module changes, a new review package is prepared, and
    /// nothing else in the draft is touched. Safety modules are never rewritten.
    /// </summary>
    [RelayCommand]
    private void StartRewrite(ReviewOperationDto? operation)
    {
        if (operation is null) return;
        RewriteTarget = operation;
        RewriteInstruction = "";
    }

    [RelayCommand]
    private void CancelRewrite() => RewriteTarget = null;

    [RelayCommand]
    private async Task RewriteModuleAsync()
    {
        if (Package is null || RewriteTarget?.NodeKey is not Guid nodeKey) return;
        if (string.IsNullOrWhiteSpace(RewriteInstruction))
        {
            Status = "请先用一句话说明要怎么改。";
            return;
        }
        IsBusy = true;
        try
        {
            var draft = await LoadDraftAsync();
            if (draft is null) return;
            var node = FindNode(draft.Document.Roots, nodeKey);
            if (node?.Content is not { } content)
            {
                Status = "草稿中没有该章节内容，无法改写。";
                return;
            }
            if (AiService.IsSafetyModule(content.Key))
            {
                Status = "安全章节只能由人工修改，不能用 AI 改写。";
                return;
            }
            var task = (await services.AutomationTasks.ListAsync())
                .FirstOrDefault(t => t.CurrentDraftRevisionId == Package.DraftRevisionId.ToString("D"));
            if (task is null)
            {
                Status = "找不到审核包所属的制册任务（草稿可能已重建）；请回到任务页重新生成。";
                return;
            }
            var sources = await CollectTaskSourcesAsync(task.Id, content.Type);
            var rewritten = await services.Ai.DraftSectionAsync(draft.Document.TargetMachineId, content.Type,
                content.Blocks, default, content.Key, sources, content.Title, RewriteInstruction.Trim());
            if (rewritten.Blocks.Count == 0)
            {
                Status = "模型没有返回可用内容：" + string.Join("；", rewritten.Missing.Concat(rewritten.Warnings).Take(3));
                return;
            }
            var applied = await services.DraftBuilds.ApplyDraftedContentAsync(task.Id,
                new Dictionary<Guid, IReadOnlyList<Core.Content.Block>> { [nodeKey] = rewritten.Blocks });
            if (!applied.IsSuccess) { Status = applied.Message ?? "写入改写结果失败。"; return; }

            // A new revision means a new review package; the old one becomes stale by design.
            var existing = await services.Review.FindForDraftAsync(applied.Value!.Id);
            if (existing.IsSuccess)
            {
                await LoadAsync(existing.Value!.Id);
                return;
            }
            var output = await services.AutomationTasks.EnsureOutputRootAsync("制册输出",
                Path.Combine(services.Paths.ExportsDir, "automation"));
            var prepared = await services.Review.PrepareReviewAsync(applied.Value!.Id, applied.Value!.ContentHash,
                new ExportPlan(applied.Value!.Document.Languages, output.Id, applied.Value!.Document.Version,
                    OverwritePolicy.VersionedName));
            if (!prepared.IsSuccess) { Status = prepared.Message ?? "改写成功，但准备新审核包失败。"; return; }
            RewriteTarget = null;
            await LoadAsync(prepared.Value!.Id);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            Status = "AI 改写不可用：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    private async Task<List<SourceDocument>> CollectTaskSourcesAsync(Guid workPackageId, Core.Model.ModuleType type)
    {
        var documents = new List<SourceDocument>();
        foreach (var source in await services.AutomationTasks.ListSourcesAsync(workPackageId))
        {
            if (string.Equals(source.PrivacyClass, nameof(SourcePrivacyClass.SecretNeverSend), StringComparison.Ordinal)) continue;
            if (source.Role is SourceRole.HmiScreenshot or SourceRole.HmiTextTable
                or SourceRole.ExplanationSource or SourceRole.Bom) continue;
            if (type == Core.Model.ModuleType.FaultTable
                && source.Role is not (SourceRole.AlarmList or SourceRole.PlcComments)) continue;
            if (type != Core.Model.ModuleType.FaultTable
                && source.Role is not (SourceRole.Spec or SourceRole.PlcComments
                    or SourceRole.ReferenceManual or SourceRole.Other)) continue;
            var text = await services.Sources.ReadBlobTextAsync(source.SourceRevisionId);
            if (text.IsSuccess && !string.IsNullOrWhiteSpace(text.Value))
                documents.Add(new SourceDocument(source.DisplayName, source.Role.ToString(), text.Value!));
        }
        return documents;
    }

    partial void OnShowAllOperationsChanged(bool value) => ApplyOperationFilter();

    private void ApplyOperationFilter()
    {
        Operations.Clear();
        var visible = ShowAllOperations
            ? _allOperations
            : _allOperations.Where(NeedsHumanDecision).ToList();
        foreach (var operation in visible) Operations.Add(operation);
        OnPropertyChanged(nameof(RiskSummary));
        OnPropertyChanged(nameof(FocusSummary));
    }

    public async Task LoadAsync(Guid packageId)
    {
        // Notes belong to the package they were written for; carrying them into another package would silently become
        // the "reason" of an unrelated decision.
        if (_packageId != packageId)
            ClearNotes();
        _packageId = packageId;
        try
        {
            await ReloadAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "读取审核包失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_packageId is Guid id) await LoadAsync(id);
    }

    [RelayCommand]
    private async Task AcceptAsync(ReviewOperationDto? operation)
    {
        if (operation is null || Package is null) return;
        await DecideAsync(operation, ReviewDecisionAction.Accept);
    }

    [RelayCommand]
    private async Task RejectAsync(ReviewOperationDto? operation)
    {
        if (operation is null || Package is null) return;
        await DecideAsync(operation, ReviewDecisionAction.Reject);
    }

    [RelayCommand]
    private async Task BatchAcceptAsync()
    {
        if (Package is null) return;
        var operations = _allOperations.Where(o => o.Status == OperationReviewStatus.NeedsReview && o.CanBatchAccept).ToList();
        if (operations.Count == 0) { Status = "没有可批量接受的低风险项。"; return; }
        IsBusy = true;
        try
        {
            var result = await services.Review.ReviewOperationsAsync(new ReviewDecisionRequest(Package.Id, Package.PackageHash,
                operations.Select(o => new ReviewDecisionItem(o.OperationId, ReviewDecisionAction.Accept)).ToList(),
                "批量接受低风险项"), Human());
            Status = result.IsSuccess ? $"已逐项记录 {operations.Count} 个低风险决定。" : result.Message ?? "批审失败。";
            if (_packageId is Guid id) await LoadAsync(id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "批审失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task RecordVisualCheckAsync()
    {
        if (Package is null) return;
        IsBusy = true;
        try
        {
            var result = await services.Review.RecordVisualCheckAsync(new VisualCheckAttestationCommand(Package.Id,
                Package.PackageHash, Artifacts.Select(a => a.BlobHash).ToList(), VisualMethod, VisualNote), Human());
            Status = result.IsSuccess ? "已记录人工视觉核验；候选 DOCX 哈希与批准文件一致。" : result.Message ?? "记录失败。";
            if (result.IsSuccess)
            {
                // The note was submitted with the attestation, so it is no longer pending.
                _notesSnapshot = NotesSnapshot();
                await LoadAsync(Package.Id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "记录视觉核验失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task ApproveAsync()
    {
        if (Package is null) return;
        IsBusy = true;
        try
        {
            var accepted = Operations.Where(o => o.Status is OperationReviewStatus.Accepted or OperationReviewStatus.AcceptedEdited)
                .Select(o => o.OperationId).ToList();
            var result = await services.Review.ApproveAndPublishAsync(new HostApprovalCommand(Package.Id, Package.PackageHash,
                Package.DraftRevisionId, accepted, Package.QaManifestHash ?? "", Package.PublicationPlanHash,
                Package.PreparedArtifactManifestHash, "确认并生成 Word"), Human());
            if (result.IsSuccess || result.Status == CommandStatus.UnknownOutcome)
            {
                PublicationPath = string.Join(Environment.NewLine, result.Value?.Attempt.Artifacts.Select(a => a.FinalRelativePath) ?? []);
                Status = result.IsSuccess
                    ? "已确认并完成发布；正式列表显示的是已批准字节。"
                    : "文件阶段需要恢复：" + (result.Message ?? "") + (result.RecoveryReference is null ? "" : "（" + result.RecoveryReference + "）");
                if (result.Value is not null) await LoadAsync(Package.Id);
            }
            else Status = result.Message ?? "批准失败。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "批准失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void OpenArtifact(ReviewArtifactDto? artifact)
    {
        if (artifact is null) return;
        var path = Path.Combine(services.Paths.Root, artifact.StagedRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(path)) services.Dialogs.OpenWithShell(path);
        else Status = "候选文件不存在：" + path;
    }

    [RelayCommand]
    private async Task AcceptEditedAsync(ReviewOperationDto? operation)
    {
        if (operation is null) return;
        await DecideAsync(operation, ReviewDecisionAction.AcceptEdited);
    }

    /// <summary>
    /// Materialises reject/edit decisions into a new draft revision and a new review package. The old package is stale and
    /// can no longer be published, so the delivered Word always matches what a person approved.
    /// </summary>
    [RelayCommand]
    private async Task ApplyDecisionsAsync()
    {
        if (Package is null) return;
        IsBusy = true;
        try
        {
            var result = await services.Review.ApplyDecisionsAsync(Package.Id, Package.PackageHash, Human());
            if (!result.IsSuccess) { Status = result.Message ?? "应用决定失败。"; return; }
            Status = "已按决定重建草稿与审核包；请重新逐页核验新文件后再确认。";
            // A new package is prepared, so notes that belonged to the old one must not become its decision reasons.
            ClearNotes();
            await LoadAsync(result.Value!.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "应用决定失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task RequestRevisionAsync()
    {
        if (Package is null) return;
        if (string.IsNullOrWhiteSpace(DecisionNote)) { Status = "请先在「确认依据」中写明修改要求。"; return; }
        IsBusy = true;
        try
        {
            var result = await services.Review.RequestRevisionAsync(new RequestRevisionCommand(Package.Id,
                Operations.Where(o => o.Status is OperationReviewStatus.NeedsReview).Select(o => o.OperationId).ToList(),
                DecisionNote.Trim()), Human());
            if (!result.IsSuccess)
            {
                Status = result.Message ?? "请求重写失败。";
                return;
            }
            // The note was submitted as the revision request, so it is no longer pending.
            _notesSnapshot = NotesSnapshot();
            // The next generation was created by the service; run it here so the user is not dropped back on a stale package.
            Status = $"已开始第 {result.Value!.RunGeneration} 轮生成，正在重新整理草稿…";
            await ReloadAsync();
            var run = await services.Automation.RunAsync(result.Value.WorkPackageId, Environment.UserName);
            Status = run.IsSuccess
                ? "重写要求已执行，新的草稿与审核包已准备；请重新核验。"
                : run.Message ?? "重写运行失败，请在「制册任务」页查看原因。";
            if (run.IsSuccess)
            {
                // The run produces a new draft; the review package must be prepared explicitly. Without this step the UI
                // jumped to a package that did not exist and left the user on the stale one.
                var task = await services.AutomationTasks.StatusAsync(result.Value.WorkPackageId);
                if (task.IsSuccess && Guid.TryParse(task.Value!.Summary.CurrentDraftRevisionId, out var headId))
                {
                    var draft = await services.DraftBuilds.LoadAsync(headId);
                    if (draft.IsSuccess)
                    {
                        var output = await services.AutomationTasks.EnsureOutputRootAsync("制册输出",
                            Path.Combine(services.Paths.ExportsDir, "automation"));
                        var prepared = await services.Review.PrepareReviewAsync(headId, draft.Value!.ContentHash,
                            new ExportPlan(draft.Value.Document.Languages, output.Id, draft.Value.Document.Version,
                                OverwritePolicy.VersionedName));
                        if (prepared.IsSuccess)
                        {
                            await LoadAsync(prepared.Value!.Id);
                            return;
                        }
                        Status = "重写已执行，但准备新审核包失败：" + (prepared.Message ?? "未知原因");
                    }
                    var found = await services.Review.FindForDraftAsync(headId);
                    if (found.IsSuccess)
                    {
                        await LoadAsync(found.Value!.Id);
                        return;
                    }
                }
            }
            await ReloadAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "请求重写失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    private async Task DecideAsync(ReviewOperationDto operation, ReviewDecisionAction action)
    {
        if (Package is null) return;
        var edited = action == ReviewDecisionAction.AcceptEdited ? EditedDescription.Trim() : null;
        if (action == ReviewDecisionAction.AcceptEdited && string.IsNullOrEmpty(edited))
        {
            Status = "修改后接受需要先在「修改后说明」中填写新说明。";
            return;
        }
        IsBusy = true;
        try
        {
            var result = await services.Review.ReviewOperationsAsync(new ReviewDecisionRequest(Package.Id, Package.PackageHash,
                [new ReviewDecisionItem(operation.OperationId, action, edited,
                    string.IsNullOrWhiteSpace(DecisionNote) ? null : DecisionNote.Trim())], null), Human());
            Status = result.IsSuccess
                ? action switch
                {
                    ReviewDecisionAction.Reject => "已拒绝；应用决定并重建后该内容才会从交付 Word 中移除。",
                    ReviewDecisionAction.AcceptEdited => "已记录修改后接受；请应用决定并重建审核包。",
                    _ => "决定已记录；高风险项已带确认依据。",
                }
                : result.Message ?? "决定失败。";
            if (result.IsSuccess)
                _notesSnapshot = NotesSnapshot();
            if (_packageId is Guid id) await LoadAsync(id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "决定失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    private async Task ReloadAsync()
    {
        if (_packageId is not Guid id) return;
        var result = await services.Review.GetReviewPackageAsync(id);
        if (!result.IsSuccess)
        {
            Status = result.Message ?? "读取审核包失败。";
            return;
        }
        var workspace = result.Value!;
        Package = workspace.Package;
        HasUnappliedDecisions = workspace.HasUnappliedDecisions;
        _allOperations = workspace.Package.Operations.ToList();
        ApplyOperationFilter();
        Artifacts.Clear();
        foreach (var artifact in workspace.Artifacts) Artifacts.Add(artifact);
        Issues.Clear();
        foreach (var issue in workspace.Package.Issues.Where(i => i.Blocking || i.Severity is "Error" or "Warning").Take(80))
            Issues.Add($"[{issue.Severity}] {issue.Message}");
        AcceptedOperationIds.Clear();
        foreach (var id2 in _allOperations.Where(o => o.Status is OperationReviewStatus.Accepted or OperationReviewStatus.AcceptedEdited)
                     .Select(o => o.OperationId)) AcceptedOperationIds.Add(id2);
        RebuildChecklist(workspace.ApprovalBlockers);
        if (workspace.CurrentApproval is not null && !workspace.ApprovalRevoked)
            Status = $"已批准：{workspace.CurrentApproval.ActorDisplayName} {workspace.CurrentApproval.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        else if (Package.Status == ReviewPackageStatus.Published)
            Status = "已发布。正式文件路径见下方。";
        else if (!Package.VisualQaAvailable)
            Status = "候选 DOCX 已生成，但尚未完成人工逐页视觉核验。请先在 Word 中打开并检查，再记录哈希确认。";
        else if (workspace.ApprovalBlockers.Count > 0)
            Status = string.Join("；", workspace.ApprovalBlockers.Take(5));
        else
            Status = "可以确认并生成 Word。";
        OnPropertyChanged(nameof(HasPackage));
        OnPropertyChanged(nameof(CanVisualCheck));
        OnPropertyChanged(nameof(CanApprove));
        OnPropertyChanged(nameof(CanApplyDecisions));
        OnPropertyChanged(nameof(CanRequestRevision));
        OnPropertyChanged(nameof(RiskSummary));
        await LoadPublicationAttemptAsync(id);
        // Notes are deliberately not touched here: a reload also follows actions that never submitted them (batch accept,
        // approve, refresh), and resetting the snapshot would hide pending text from the leave prompt.
    }

    /// <summary>
    /// The release checklist: every gate between "a package exists" and "the Word is delivered", each with its live
    /// state. One explicit list replaces gates that were scattered across pages and statuses.
    /// </summary>
    private void RebuildChecklist(IReadOnlyList<string> approvalBlockers)
    {
        Checklist.Clear();
        if (Package is null) return;
        Checklist.Add($"{(Package.Status == ReviewPackageStatus.Ready ? "✓" : "✗")} 审核包状态：{Package.Status}");
        var unresolved = _allOperations.Count(o => o.Status is OperationReviewStatus.NeedsReview or OperationReviewStatus.Proposed);
        Checklist.Add($"{(unresolved == 0 ? "✓" : "✗")} 审核决定：{unresolved} 项未处理"
                      + (unresolved == 0 ? "。" : $"（其中高风险 {_allOperations.Count(o => NeedsHumanDecision(o) && !o.CanBatchAccept)} 项）。"));
        var pendingConfirmations = _allOperations.Count(o =>
            o.Kind == ChangeOperationKind.ResolveIssue && o.Status == OperationReviewStatus.NeedsReview);
        if (pendingConfirmations > 0)
            Checklist.Add($"✗ 待确认内容：{pendingConfirmations} 项需逐项确认，确认后必须「应用决定并重建」才能发布。");
        Checklist.Add($"{(HasUnappliedDecisions ? "✗" : "✓")} 决定应用：{(HasUnappliedDecisions ? "有决定尚未应用到草稿。" : "全部决定已应用。")}");
        Checklist.Add($"{(Package.VisualQaAvailable ? "✓" : "✗")} 视觉核验：{(Package.VisualQaAvailable ? "已完成人工逐页核验。" : "尚未完成（先机器预检，再人工核验）。")}");
        var blocking = Package.Issues.Where(i => i.Blocking).ToList();
        Checklist.Add(blocking.Count == 0
            ? "✓ 完整性检查：无阻断问题。"
            : $"✗ 完整性检查：{blocking.Count} 项阻断问题。");
        foreach (var blocker in blocking.Take(5))
            Checklist.Add($"    · {blocker.Message}");
        if (approvalBlockers.Count > 0)
            Checklist.Add($"✗ 批准前置：{string.Join("；", approvalBlockers.Take(3))}");
    }

    [RelayCommand]
    private async Task RunPrecheckAsync()
    {
        if (Package is null) return;
        IsBusy = true;
        try
        {
            PrecheckLines.Clear();
            var result = await services.Review.MachineQaPrecheckAsync(Package.Id);
            if (!result.IsSuccess) { Status = result.Message ?? "机器预检失败。"; return; }
            foreach (var line in result.Value!) PrecheckLines.Add(line);
            Status = result.Value!.Any(l => l.StartsWith("✗", StringComparison.Ordinal))
                ? "机器预检发现问题；请优先检查标记 ✗ 的内容，再进行人工核验。"
                : "机器预检全部通过；仍需人工逐页视觉核验后才能发布。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "机器预检失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    /// <summary>Reloads the newest attempt; a package that was never approved simply has none.</summary>
    private async Task LoadPublicationAttemptAsync(Guid packageId)
    {
        var result = await services.Review.GetLatestPublicationAttemptAsync(packageId);
        PublicationAttempt = result.IsSuccess ? result.Value : null;
    }

    [RelayCommand]
    private async Task RecoverPublicationAsync()
    {
        if (PublicationAttempt is not { } attempt)
            return;
        IsBusy = true;
        try
        {
            var result = await services.Review.ReconcilePublicationAsync(attempt.Id, attempt.RowVersion);
            if (!result.IsSuccess)
            {
                Status = result.Message ?? "发布恢复失败。";
                return;
            }
            var status = result.Value!;
            Status = status.Status == PublicationAttemptStatus.Completed
                ? "发布恢复完成；正式文件已就位。"
                : $"恢复检查完成：{status.CompletedArtifacts}/{status.TotalArtifacts} 个文件完成"
                  + (status.LastError is { Length: > 0 } error ? $"；{error}" : "。");
            if (_packageId is Guid id) await LoadAsync(id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "发布恢复失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    private static string AttemptStatusName(PublicationAttemptStatus status) => status switch
    {
        PublicationAttemptStatus.Staged => "已登记，待写入文件",
        PublicationAttemptStatus.DbCommitted => "数据库已提交，待写入文件",
        PublicationAttemptStatus.RecoveryRequired => "需要恢复",
        PublicationAttemptStatus.Completed => "已完成",
        PublicationAttemptStatus.Failed => "失败",
        PublicationAttemptStatus.Cancelled => "已取消",
        _ => status.ToString(),
    };

    private static ActorContext Human() => new(ActorKind.Human, Environment.UserName, Environment.UserName);
}
