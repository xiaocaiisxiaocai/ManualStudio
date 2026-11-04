using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>Import an explanation source, batch-review candidate groups, then publish a separate knowledge release.</summary>
public sealed partial class KnowledgeSourceViewModel(AppServices services) : ViewModelBase, IActivatable
{
    private readonly List<Guid> _decisionIds = [];
    private int _decisionGeneration;
    private Guid? _activeReleaseId;
    private Guid? _importedRevisionId;
    private string? _nextCursor;

    public ObservableCollection<WorkPackageSummary> Tasks { get; } = [];
    public ObservableCollection<SourceRevisionSummary> Sources { get; } = [];
    public ObservableCollection<KnowledgeConflictGroupDto> Groups { get; } = [];
    public ObservableCollection<KnowledgeCandidateDto> Candidates { get; } = [];

    [ObservableProperty] public partial WorkPackageSummary? SelectedTask { get; set; }
    [ObservableProperty] public partial SourceRevisionSummary? SelectedSource { get; set; }
    [ObservableProperty] public partial KnowledgeConflictGroupDto? SelectedGroup { get; set; }
    [ObservableProperty] public partial KnowledgeCandidateDto? SelectedCandidate { get; set; }
    /// <summary>Scope the decision is recorded in: builtin, series:&lt;id&gt; or machine:&lt;id&gt;.</summary>
    [ObservableProperty] public partial string ScopeOwnerKey { get; set; } = "builtin";
    /// <summary>Cross-source publishing is an explicit choice, never an implicit side effect of the global decision list.</summary>
    [ObservableProperty] public partial bool IncludeAllSources { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }

    public ObservableCollection<KnowledgeDecisionRecordDto> Decisions { get; } = [];

    public void Activate() => _ = RefreshAsync();

    partial void OnSelectedTaskChanged(WorkPackageSummary? value)
    {
        ScopeOwnerKey = value is null ? "builtin" : $"machine:{value.TargetMachineId}";
        _ = LoadSourcesAsync(value);
    }

    partial void OnSelectedSourceChanged(SourceRevisionSummary? value) => _ = LoadGroupsAsync();
    partial void OnIncludeAllSourcesChanged(bool value) => _ = LoadDecisionsAsync();

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (_nextCursor is null) return;
        await LoadGroupsAsync(_nextCursor);
    }
    partial void OnSelectedGroupChanged(KnowledgeConflictGroupDto? value)
    {
        Candidates.Clear();
        if (value is null) return;
        foreach (var candidate in value.Candidates) Candidates.Add(candidate);
        SelectedCandidate = Candidates.FirstOrDefault(c => c.Status == CandidateStatus.ReviewReady) ?? Candidates.FirstOrDefault();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var selected = SelectedTask?.Id;
        Tasks.Clear();
        foreach (var task in await services.AutomationTasks.ListAsync()) Tasks.Add(task);
        SelectedTask = Tasks.FirstOrDefault(t => t.Id == selected) ?? Tasks.FirstOrDefault();
        var active = await services.KnowledgeReleases.GetActiveReleaseAsync();
        _activeReleaseId = active.IsSuccess ? active.Value!.Id : null;
        Status = _activeReleaseId is null ? "当前没有已发布知识版本。" : $"当前活动知识版本：v{active.Value!.Version}";
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        if (SelectedSource is null)
        {
            Status = "请选择任务中的释义来源。释义来源需在「制册任务」页以 ExplanationSource 角色添加。";
            return;
        }
        IsBusy = true;
        try
        {
            var imported = await services.KnowledgeImport.ImportAsync(SelectedSource.SourceRevisionId,
                new KnowledgeImportOptions(false, false, true, null), SelectedSource.BlobHash, Human());
            if (!imported.IsSuccess) { Status = imported.Message ?? "导入失败。"; return; }
            _importedRevisionId = SelectedSource.SourceRevisionId;
            Status = imported.Value!.ReusedExisting
                ? "同一来源哈希已导入，复用既有候选与决定，未重跑 AI。"
                : $"已解析 {imported.Value.CandidateCount} 条候选，分为 {imported.Value.GroupCount} 组，等待批量审核。";
            await LoadGroupsAsync();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task AcceptAsync()
    {
        if (SelectedGroup is null || SelectedCandidate is null) return;
        await DecideAsync(SelectedGroup, SelectedCandidate, KnowledgeDecisionAction.ApproveVariant, "逐项接受");
    }

    [RelayCommand]
    private async Task RejectAsync()
    {
        if (SelectedGroup is null || SelectedCandidate is null) return;
        await DecideAsync(SelectedGroup, SelectedCandidate, KnowledgeDecisionAction.Reject, "拒绝候选");
    }

    /// <summary>
    /// Batch-approves every group with exactly one candidate and no blocking conflict: the machine-resolvable
    /// majority. The person then only reviews true conflicts. Scope conditions are preserved per candidate, so a
    /// scoped item never becomes a generic one.
    /// </summary>
    [RelayCommand]
    private async Task BatchApproveUniqueAsync()
    {
        IsBusy = true;
        try
        {
            var requests = Groups
                .Where(g => !g.HasBlockingConflict && g.Candidates.Count == 1
                            && g.Candidates[0].Status != CandidateStatus.Accepted)
                .Select(g => new KnowledgeDecisionRequest(g.GroupId, g.GroupVersion, KnowledgeDecisionAction.ApproveVariant,
                    g.Candidates[0].Description, BuildDecisionScopeJson(g.Candidates[0], ScopeOwnerKey),
                    "批量通过：唯一候选，无冲突", [g.Candidates[0].CandidateId]))
                .ToList();
            if (requests.Count == 0)
            {
                Status = "当前来源没有可批量通过的唯一候选分组；请逐项处理冲突分组。";
                return;
            }
            var result = await services.KnowledgeImport.SubmitDecisionsAsync(requests, Human());
            if (!result.IsSuccess) { Status = result.Message ?? "批量通过失败，请刷新候选后重试。"; return; }
            _decisionIds.AddRange(result.Value!.Select(d => d.Id));
            Status = $"已批量通过 {result.Value!.Count} 个唯一候选分组；请继续处理冲突分组，或直接发布知识版本。";
            await LoadGroupsAsync();
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task PublishAsync()
    {
        IsBusy = true;
        try
        {
            // Publish from the current source/option selection, never from a cached decision list.
            await LoadDecisionsAsync();
            if (_decisionIds.Count == 0)
            {
                Status = "当前选择下没有可发布的审核决定；请确认来源与「全部来源」选项后再发布。";
                return;
            }
            var preview = await services.KnowledgeReleases.PrepareReleaseAsync(_decisionIds, _activeReleaseId, Human());
            if (!preview.IsSuccess) { Status = preview.Message ?? "准备知识发布失败。"; return; }
            var approval = await services.KnowledgeReleases.ApproveReleaseAsync(preview.Value!.Id, preview.Value.PreviewHash,
                preview.Value.CandidateDecisionManifestHash, _activeReleaseId, Human());
            if (!approval.IsSuccess) { Status = approval.Message ?? "知识批准失败。"; return; }
            var published = await services.KnowledgeReleases.PublishReleaseAsync(approval.Value!.Id, _activeReleaseId, Human());
            Status = published.IsSuccess
                ? $"知识版本 v{published.Value!.Version} 已发布；只有明确选中的候选进入共享知识。"
                : published.Message ?? "知识发布失败。";
            if (published.IsSuccess)
            {
                _activeReleaseId = published.Value!.Id;
                await LoadDecisionsAsync();
            }
        }
        finally { IsBusy = false; }
    }

    private async Task DecideAsync(KnowledgeConflictGroupDto group, KnowledgeCandidateDto candidate,
        KnowledgeDecisionAction action, string reason)
    {
        IsBusy = true;
        try
        {
            var result = await services.KnowledgeImport.SubmitDecisionsAsync([
                new KnowledgeDecisionRequest(group.GroupId, group.GroupVersion, action,
                    action == KnowledgeDecisionAction.ApproveVariant ? candidate.Description : null,
                    BuildDecisionScopeJson(candidate, ScopeOwnerKey), reason, [candidate.CandidateId]),
            ], Human());
            if (!result.IsSuccess) { Status = result.Message ?? "保存审核决定失败。"; return; }
            _decisionIds.AddRange(result.Value!.Select(d => d.Id));
            Status = action == KnowledgeDecisionAction.Reject ? "已拒绝该候选。" : "已接受该候选；共享库尚未发布。";
            await LoadGroupsAsync();
        }
        finally { IsBusy = false; }
    }

    private async Task LoadSourcesAsync(WorkPackageSummary? task)
    {
        Sources.Clear();
        if (task is null) { await LoadGroupsAsync(); return; }
        foreach (var source in (await services.AutomationTasks.ListSourcesAsync(task.Id))
                     .Where(s => s.Role == SourceRole.ExplanationSource)) Sources.Add(source);
        var first = Sources.FirstOrDefault();
        if (!Equals(SelectedSource, first)) SelectedSource = first; // the change handler reloads groups
        else await LoadGroupsAsync();
    }

    private async Task LoadGroupsAsync(string? cursor = null)
    {
        var filter = SelectedSource is { } source
            ? JsonSerializer.Serialize(new { sourceRevisionId = source.SourceRevisionId })
            : "{}";
        var page = await services.KnowledgeImport.GetGroupsAsync(filter, cursor, 100);
        if (!page.IsSuccess) { Status = page.Message ?? "读取候选失败。"; return; }
        if (cursor is null) Groups.Clear();
        foreach (var group in page.Value!.Groups) Groups.Add(group);
        _nextCursor = page.Value.NextCursor;
        if (cursor is null) SelectedGroup = Groups.FirstOrDefault(g => g.HasBlockingConflict) ?? Groups.FirstOrDefault();
        if (Groups.Count == 0)
            Status = SelectedSource is null ? "请先选择任务与释义来源。" : "当前来源还没有候选分组；请先导入释义来源。";
        await LoadDecisionsAsync();
    }

    /// <summary>
    /// Decisions are reloaded from the database, so a restart or a second session can still publish what was reviewed
    /// instead of an in-memory list that no longer exists. A generation counter makes a late response from a superseded
    /// source/option combination fail silently instead of poisoning the publish set.
    /// </summary>
    private async Task LoadDecisionsAsync()
    {
        var generation = ++_decisionGeneration;
        var loaded = new List<KnowledgeDecisionRecordDto>();
        if (IncludeAllSources || SelectedSource is not null)
        {
            var filter = IncludeAllSources
                ? "{\"publishableOnly\":true}"
                : JsonSerializer.Serialize(new
                {
                    publishableOnly = true,
                    sourceRevisionId = SelectedSource!.SourceRevisionId,
                });
            string? cursor = null;
            for (var guard = 0; guard < 5; guard++)
            {
                var page = await services.KnowledgeImport.GetDecisionsAsync(filter, cursor, 200);
                if (!page.IsSuccess) return;
                loaded.AddRange(page.Value!.Decisions);
                cursor = page.Value.NextCursor;
                if (cursor is null) break;
            }
        }
        if (generation != _decisionGeneration) return;
        Decisions.Clear();
        _decisionIds.Clear();
        foreach (var decision in loaded)
        {
            Decisions.Add(decision);
            _decisionIds.Add(decision.DecisionId);
        }
    }

    /// <summary>
    /// The decision scope carries the candidate's source conditions under the chosen owner key, mapped onto the
    /// published rule keys (heading→group, screenTitle, direction, variant): dropping them would publish a scoped
    /// item as a generic one that auto-applies across scopes.
    /// </summary>
    private static string BuildDecisionScopeJson(KnowledgeCandidateDto candidate, string scopeOwnerKey)
    {
        var scope = new JsonObject();
        var group = !string.IsNullOrWhiteSpace(candidate.GroupHeading) ? candidate.GroupHeading.Trim() : null;
        if (group is not null) scope["group"] = group;
        if (!string.IsNullOrWhiteSpace(candidate.ContextJson)
            && JsonNode.Parse(candidate.ContextJson) is JsonObject context)
        {
            if (!scope.ContainsKey("group") && TextOf(context, "group") is { } ruleGroup) scope["group"] = ruleGroup;
            if (TextOf(context, "screenTitle") is { } screen) scope["screenTitle"] = screen;
            CopyStrings(context, scope, "direction");
            CopyStrings(context, scope, "variant");
            CopyStrings(context, scope, "mechanismTags");
            CopyStrings(context, scope, "features");
        }
        scope["scopeOwnerKey"] = JsonValue.Create(scopeOwnerKey);
        return scope.ToJsonString();
    }

    private static string? TextOf(JsonObject source, string key) =>
        source.TryGetPropertyValue(key, out var value) && value is JsonValue text
        && text.TryGetValue<string>(out var result) && !string.IsNullOrWhiteSpace(result) ? result : null;

    private static void CopyStrings(JsonObject source, JsonObject target, string key)
    {
        if (target.ContainsKey(key)) return;
        if (source.TryGetPropertyValue(key, out var value) && value is JsonArray items)
        {
            var copied = new JsonArray();
            foreach (var item in items.OfType<JsonValue>()) copied.Add(item.DeepClone());
            if (copied.Count > 0) target[key] = copied;
        }
    }

    private static ActorContext Human() => new(ActorKind.Human, Environment.UserName, Environment.UserName);
}
