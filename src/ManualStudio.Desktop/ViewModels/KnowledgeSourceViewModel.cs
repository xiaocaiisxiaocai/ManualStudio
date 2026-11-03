using System.Collections.ObjectModel;
using System.Text.Json;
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

    [RelayCommand]
    private async Task PublishAsync()
    {
        if (_decisionIds.Count == 0)
        {
            Status = "还没有审核通过的决定（决定从数据库读取，重启后仍然有效）。请先逐组接受候选。";
            return;
        }
        IsBusy = true;
        try
        {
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
                    JsonSerializer.Serialize(new { scopeOwnerKey = ScopeOwnerKey }), reason, [candidate.CandidateId]),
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
        if (task is null) return;
        foreach (var source in (await services.AutomationTasks.ListSourcesAsync(task.Id))
                     .Where(s => s.Role == SourceRole.ExplanationSource)) Sources.Add(source);
        SelectedSource = Sources.FirstOrDefault();
        await LoadGroupsAsync();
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
    /// instead of an in-memory list that no longer exists.
    /// </summary>
    private async Task LoadDecisionsAsync()
    {
        Decisions.Clear();
        _decisionIds.Clear();
        if (!IncludeAllSources && SelectedSource is null) return;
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
            foreach (var decision in page.Value!.Decisions)
            {
                Decisions.Add(decision);
                if (!_decisionIds.Contains(decision.DecisionId)) _decisionIds.Add(decision.DecisionId);
            }
            cursor = page.Value.NextCursor;
            if (cursor is null) break;
        }
    }

    private static ActorContext Human() => new(ActorKind.Human, Environment.UserName, Environment.UserName);
}
