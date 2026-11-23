using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.AI;
using ManualStudio.Assembly;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;
using ManualStudio.Export;
using ManualStudio.Import;

namespace ManualStudio.Desktop.ViewModels;

public enum DropPlacement
{
    Before,
    After,
    Inside,
}

/// <summary>
/// The assembly workbench for one manual: library on the left, structure tree in the middle,
/// block editor / preview on the right and completeness issues at the bottom.
/// </summary>
public sealed partial class WorkbenchViewModel : ViewModelBase, IUnsavedWork
{
    internal sealed class PendingExport(string language, string stagedPath, string finalPath)
    {
        public string Language { get; } = language;
        public string StagedPath { get; } = stagedPath;
        public string FinalPath { get; } = finalPath;
        public string? BackupPath { get; set; }
        public bool Published { get; set; }
    }

    internal sealed class ExportRecoveryException(
        string recoveryDirectory,
        IReadOnlyList<string> possiblyPublishedFiles,
        IReadOnlyList<string> backupFiles,
        IReadOnlyList<string> rollbackErrors,
        Exception cause)
        : IOException("发布失败后未能完全恢复原文件。", cause)
    {
        public string RecoveryDirectory { get; } = recoveryDirectory;
        public IReadOnlyList<string> PossiblyPublishedFiles { get; } = possiblyPublishedFiles;
        public IReadOnlyList<string> BackupFiles { get; } = backupFiles;
        public IReadOnlyList<string> RollbackErrors { get; } = rollbackErrors;
    }

    private readonly AppServices _services;
    private readonly MainViewModel _main;
    private Manual _manual;
    private MachineLineage _lineage;
    private Dictionary<int, Module> _modules = [];
    private IReadOnlySet<int> _shared = new HashSet<int>();
    private Dictionary<int, RenderedSection> _sections = [];
    private ManualNode? _editorNode;
    private List<AiFinding> _aiFindings = [];
    private string? _checkedFingerprint;
    private bool _suppressSelection;
    private ManualNode? _inlineEditingNode;
    private string _savedManualTitle;
    private string? _sourceChapterTitle;
    private string? _displayChapterTitle;

    /// <summary>Incremented for every editor switch, so an older switch that finishes late cannot win.</summary>
    private int _switchVersion;

    public WorkbenchViewModel(AppServices services, MainViewModel main, int manualId)
    {
        _services = services;
        _main = main;
        _manual = services.Manuals.Load(manualId) ?? throw new InvalidOperationException("手册已被删除。");
        _lineage = services.Machines.Lineage(_manual.MachineId);
        MachineLabel = $"{_lineage.Machine.Code}  {_lineage.Machine.Name}";
        _savedManualTitle = ManualTitles.Resolve(_manual, _lineage, services.Settings.GlobalVariables());
        ManualTitle = _savedManualTitle;
        ManualNo = _manual.ManualNo;
        ManualVersion = _manual.Version;
        LibraryType = Labels.AllModuleTypes[0];
        RefreshLibrary();
        Rebuild();
    }

    public string MachineLabel { get; private set; }

    /// <summary>What the manual is made from, shown as chips under the title.</summary>
    [ObservableProperty] public partial string ScreenCountText { get; set; } = "";
    [ObservableProperty] public partial string PartsCountText { get; set; } = "";
    [ObservableProperty] public partial string DocumentCountText { get; set; } = "";

    /// <summary>The steps of making a manual, each done or still to do; they follow the real state of the manual.</summary>
    public ObservableCollection<StepViewModel> Steps { get; } = [];

    /// <summary>Languages other than Traditional Chinese are placeholders until translation comes back.</summary>
    public IReadOnlyList<string> OtherLanguages { get; } = ["English", "ไทย", "Tiếng Việt"];

    private void RefreshOverview(RenderedManual rendered, IReadOnlyList<Issue> issues)
    {
        var screens = _services.Hmi.Screens(_manual).Count;
        var parts = rendered.AllSections().Where(s => s.ModuleType == ModuleType.Bom)
            .SelectMany(s => s.Blocks).OfType<ManualStudio.Core.Content.TableBlock>().Sum(t => t.Rows.Count);
        var documents = _services.Ai.Documents(_manual.MachineId).Count;
        ScreenCountText = $"人机画面 {screens}";
        PartsCountText = $"料件清单 {parts} 行";
        DocumentCountText = $"规格/PLC/报警 {documents} 份";
        var blocking = issues.Count(ReleaseRules.Blocks);
        Steps.Clear();
        Steps.Add(new StepViewModel("章节组装", true));
        Steps.Add(new StepViewModel(screens > 0 ? $"人机画面 {screens} 张" : "人机画面", screens > 0));
        Steps.Add(new StepViewModel(parts > 0 ? $"料件清单 {parts} 行" : "料件清单", parts > 0));
        Steps.Add(new StepViewModel("检查", blocking == 0));
        Steps.Add(new StepViewModel("生成 Word", false));
    }
    public IReadOnlyList<Choice> LibraryTypes => Labels.AllModuleTypes;
    public ObservableCollection<LibraryItemViewModel> LibraryItems { get; } = [];
    public ObservableCollection<NodeViewModel> Roots { get; } = [];
    public ObservableCollection<IssueViewModel> Issues { get; } = [];

    [ObservableProperty] public partial string ManualTitle { get; set; }
    [ObservableProperty] public partial string ManualNo { get; set; }
    [ObservableProperty] public partial string ManualVersion { get; set; }
    [ObservableProperty] public partial string RenderedTitle { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string IssueSummary { get; set; } = "";
    [ObservableProperty] public partial string IssueHeader { get; set; } = "待检查";
    [ObservableProperty] public partial bool IsIssuesExpanded { get; set; }
    [ObservableProperty] public partial string LibrarySearch { get; set; } = "";
    [ObservableProperty] public partial Choice LibraryType { get; set; }
    [ObservableProperty] public partial LibraryItemViewModel? SelectedLibraryItem { get; set; }
    [ObservableProperty] public partial NodeViewModel? SelectedNode { get; set; }
    [ObservableProperty] public partial IssueViewModel? SelectedIssue { get; set; }

    /// <summary>A <see cref="ChapterEditorViewModel"/>, a <see cref="ModuleEditorViewModel"/> or null.</summary>
    [ObservableProperty] public partial ViewModelBase? Editor { get; set; }

    [ObservableProperty] public partial RenderedSection? PreviewSection { get; set; }
    [ObservableProperty] public partial bool IsAiBusy { get; set; }
    [ObservableProperty] public partial bool IsImportBusy { get; set; }
    public ObservableCollection<PreviewSectionViewModel> ManualPreview { get; } = [];

    /// <summary>
    /// Clicking a section edits it where it is, like a document. The section left behind is saved on the way: there is no
    /// 完成 and no prompt. Shared sections are edited here too and saved into the module library.
    /// </summary>
    internal async Task BeginPreviewEditAsync(int nodeId)
    {
        var node = _manual.Nodes.FirstOrDefault(n => n.Id == nodeId);
        if (node is null || node == _inlineEditingNode) return;
        if (HasPendingEdits)
        {
            if (!await TryAsync(PersistEditor)) return;
            Rebuild(node);
        }
        var target = Roots.SelectMany(n => n.SelfAndDescendants()).FirstOrDefault(n => n.Node == node);
        if (target is null) return;
        _suppressSelection = true;
        SelectedNode = target;
        _suppressSelection = false;
        ++_switchVersion;
        LoadEditor(target);
        _inlineEditingNode = target.Node;
        RefreshInlineEditors();
    }

    /// <summary>The workbench saves by itself when the user leaves a section or the page.</summary>
    public bool SavesAutomatically => true;

    internal void CancelPreviewEdit()
    {
        var active = Roots.SelectMany(n => n.SelfAndDescendants()).FirstOrDefault(n => n.Node == _editorNode);
        LoadEditor(active);
        _inlineEditingNode = null;
        RefreshInlineEditors();
    }

    partial void OnEditorChanged(ViewModelBase? value) => RefreshInlineEditors();

    private void RefreshInlineEditors()
    {
        foreach (var item in ManualPreview)
        {
            item.IsAdjusting = _inlineEditingNode is not null && _inlineEditingNode == _editorNode
                && item.Section.NodeId == _editorNode.Id;
            item.Editor = item.IsAdjusting ? Editor : null;
        }
    }

    public bool HasPendingEdits => Editor switch
    {
        ChapterEditorViewModel c => c.IsDirty,
        ModuleEditorViewModel m => m.IsDirty,
        _ => false,
    };

    public bool HasUnsavedChanges => HasPendingEdits || ManualTitle != _savedManualTitle
        || ManualNo != _manual.ManualNo || ManualVersion != _manual.Version;

    public void DiscardPending()
    {
        ManualTitle = _savedManualTitle;
        ManualNo = _manual.ManualNo;
        ManualVersion = _manual.Version;
        LoadEditor(SelectedNode);
    }

    public async Task<bool> TrySavePendingAsync() => await TryAsync(PersistEditor);

    // ---------- library ----------

    partial void OnLibrarySearchChanged(string value) => RefreshLibrary();
    partial void OnLibraryTypeChanged(Choice value) => RefreshLibrary();

    private void RefreshLibrary()
    {
        var type = LibraryType?.Value as ModuleType?;
        var values = ManualRenderer.BuildVariables(_manual, _lineage,
            new RenderOptions { GlobalVariables = _services.Settings.GlobalVariables() });
        LibraryItems.Clear();
        foreach (var module in _services.Library.ListVisible(_lineage, LibrarySearch, type))
            LibraryItems.Add(new LibraryItemViewModel(module, OwnerLabel(module),
                InlineText.Resolve(module.Title, key => values.GetValueOrDefault(key, "尚未填写"))));
    }

    private string OwnerLabel(Module module) => module.Scope switch
    {
        ModuleScope.Machine when module.MachineId == _lineage.Machine.Id => module.BaseModuleId is null ? "本机型" : "本机型覆盖",
        ModuleScope.Machine => "继承 " + (_lineage.Chain.FirstOrDefault(m => m.Id == module.MachineId)?.Code ?? ""),
        _ => Labels.Of(module.Scope),
    };

    // ---------- tree ----------

    /// <summary>Re-renders the manual and rebuilds the tree, keeping selection and collapsed chapters.</summary>
    private void Rebuild(ManualNode? select = null)
    {
        var collapsed = Roots.SelectMany(r => r.SelfAndDescendants()).Where(n => !n.IsExpanded).Select(n => n.Node).ToHashSet();
        select ??= SelectedNode?.Node;

        var titleUnchanged = ManualTitle == _savedManualTitle;
        var render = _services.Manuals.Render(_manual);
        _savedManualTitle = render.Manual.Title;
        if (titleUnchanged) ManualTitle = _savedManualTitle;
        RenderedTitle = render.Manual.Title;
        _inlineEditingNode = null;
        if (_checkedFingerprint != SixChapterConflictChecks.Fingerprint(render.Manual)) _aiFindings = [];
        foreach (var item in ManualPreview) { item.IsAdjusting = false; item.Editor = null; }
        ManualPreview.Clear();
        _shared = _services.Manuals.SharedModuleIds(_manual);
        foreach (var root in render.Manual.AllSections())
            ManualPreview.Add(new PreviewSectionViewModel(this, root) { IsShared = root.ModuleId is int id && _shared.Contains(id) });
        _sections = render.Manual.AllSections().ToDictionary(s => s.NodeId);
        _modules = _services.Library.GetMany(_manual.Nodes.Where(n => n.ModuleId is not null).Select(n => n.ModuleId!.Value));
        // Only what stops the Word from being generated is marked in the contents; reminders stay in the issue list.
        var flagged = render.Issues.Where(i => ReleaseRules.Blocks(i) && i.NodeId is not null).Select(i => i.NodeId!.Value).ToHashSet();

        _suppressSelection = true;
        try
        {
            Roots.Clear();
            foreach (var root in _manual.Roots)
                Roots.Add(BuildNode(root, null, collapsed, flagged));

            Issues.Clear();
            var whereById = render.Manual.AllSections().ToDictionary(s => s.NodeId, s => s.Heading);
            string WhereOf(int? nodeId) => nodeId is int id && whereById.TryGetValue(id, out var heading) ? heading : "";
            foreach (var issue in render.Issues.OrderByDescending(i => i.Severity))
                Issues.Add(new IssueViewModel(issue) { Where = WhereOf(issue.NodeId) });
            // An empty chapter is already listed by the renderer; the conflict check would only repeat it as 不一致.
            foreach (var conflict in SixChapterConflictChecks.Check(render.Manual).Where(c => !c.Problem.StartsWith("章节尚无内容", StringComparison.Ordinal)))
                Issues.Add(new IssueViewModel(new Issue(conflict.Severity, "content.conflict",
                    conflict.Problem + "\n" + conflict.Quote + "\n" + conflict.Suggestion, conflict.NodeId))
                { Where = WhereOf(conflict.NodeId) });
            var errors = render.Issues.Count(i => i.Severity == IssueSeverity.Error);
            var warnings = render.Issues.Count(i => i.Severity == IssueSeverity.Warning);
            IssueSummary = $"检查结果：{Issues.Count} 项，错误 {errors}，完整性警告 {warnings}";
            HasSimplifiedText = render.Issues.Any(i => i.Code == "review.simplified");
            HasUndescribedElements = render.Issues.Any(i => i.Code == "screen.element-undescribed");

            // Node ids change when the structure is saved, so AI findings are re-linked by section heading.
            var byHeading = render.Manual.AllSections().GroupBy(s => s.Heading).ToDictionary(g => g.Key, g => g.First().NodeId);
            foreach (var finding in _aiFindings)
            {
                var issue = AiIssue(finding, byHeading.TryGetValue(finding.Section, out var id) ? id : null);
                Issues.Add(new IssueViewModel(issue) { Where = WhereOf(issue.NodeId) });
            }
            IssueHeader = $"待检查  {Issues.Count} 项 · 点击定位";
            ShowProblemsInPlace();
            RefreshOverview(render.Manual, render.Issues);
            if (_aiFindings.Count > 0)
                IssueSummary += $"；AI 意见 {_aiFindings.Count} 条";

            SelectedNode = select is null ? null : Roots.SelectMany(r => r.SelfAndDescendants()).FirstOrDefault(n => n.Node == select);
        }
        finally
        {
            _suppressSelection = false;
        }
        LoadEditor(SelectedNode);
    }

    private NodeViewModel BuildNode(ManualNode node, NodeViewModel? parent, HashSet<ManualNode> collapsed, HashSet<int> flagged)
    {
        var vm = new NodeViewModel(node, parent) { IsExpanded = !collapsed.Contains(node) };
        _sections.TryGetValue(node.Id, out var section);
        vm.Number = section?.Number ?? "";
        vm.Marker = flagged.Contains(node.Id) ? "⚠" : "";

        if (node.Kind == NodeKind.Chapter)
        {
            vm.Title = section?.Title ?? node.Title ?? "";
            vm.Badge = "章节";
        }
        else if (node.ModuleId is int id && _modules.TryGetValue(id, out var module))
        {
            vm.Title = section?.Title ?? module.Title;
            vm.IsExcluded = section is null;
            vm.Badge = vm.IsExcluded ? "条件排除" : ModuleBadge(node, module);
        }
        else
        {
            vm.Title = "（模块已删除）";
            vm.Badge = "错误";
        }

        foreach (var child in node.OrderedChildren)
            vm.Children.Add(BuildNode(child, vm, collapsed, flagged));
        return vm;
    }

    private string ModuleBadge(ManualNode node, Module module)
    {
        if (module.Scope != ModuleScope.Machine)
            return $"{Labels.Of(module.Scope)} v{module.Version}";
        if (module.MachineId != _lineage.Machine.Id)
            return "继承";
        return module.BaseModuleId is null ? "本机型" : "本机型覆盖";
    }

    partial void OnSelectedNodeChanged(NodeViewModel? oldValue, NodeViewModel? newValue)
    {
        if (_inlineEditingNode is not null)
        {
            PreviewSection = newValue is not null ? _sections.GetValueOrDefault(newValue.Node.Id) : null;
            return;
        }
        if (!_suppressSelection)
            _ = SwitchEditorAsync(newValue, ++_switchVersion);
    }

    partial void OnSelectedIssueChanged(IssueViewModel? value)
    {
        if (value?.Issue.NodeId is int nodeId
            && Roots.SelectMany(r => r.SelfAndDescendants()).FirstOrDefault(n => n.Node.Id == nodeId) is { } target)
        {
            for (var p = target.Parent; p is not null; p = p.Parent)
                p.IsExpanded = true;
            SelectedNode = target;
        }
    }

    /// <summary>
    /// Fills what a 缺资料 item asks for where it lives: missing data goes into the machine's data (every manual of the
    /// machine and every place in this one shows it at once), the manual number into the manual information.
    /// </summary>
    [RelayCommand]
    private async Task FillIssue(IssueViewModel? issue)
    {
        if (issue is null || !await EnsureEditorSavedAsync("填写前，要保存当前修改吗？"))
            return;
        if (issue.Issue.Code == "manual.no-number")
        {
            if (await _services.Dialogs.AskAsync("填写手册编号", "手册编号", ManualNo) is not { Text: { Length: > 0 } number })
                return;
            ManualNo = number.Trim();
            await SaveEditor();
            Status = $"手册编号已填写：{ManualNo}。";
            return;
        }
        var machine = _services.Machines.Get(_manual.MachineId);
        if (machine is null)
            return;
        var filled = new Dictionary<string, string>();
        foreach (var name in issue.Issue.Missing)
        {
            var owner = VariableCatalog.All.FirstOrDefault(definition => definition.Key == name)?.Source switch
            {
                VariableSource.Global => "公司资料",
                VariableSource.Builtin when name is VariableCatalog.ManualNo or VariableCatalog.ManualTitle or VariableCatalog.ManualVersion => "本册信息",
                _ => $"机型 {machine.Code} 的资料",
            };
            if (await _services.Dialogs.AskAsync($"填写「{name}」（存入{owner}）", name) is not { Text: { Length: > 0 } value })
                break;
            filled[name] = value.Trim();
        }
        if (filled.Count == 0)
            return;
        if (!await TryAsync(() => SaveFilledData(filled)))
            return;
        Rebuild(_editorNode);
        Status = $"已填写 {string.Join("、", filled.Keys)}，使用这些资料的位置已更新。";
    }

    /// <summary>Problems of the manual as a whole (number, empty chapters…), shown above the document.</summary>
    public ObservableCollection<IssueViewModel> ManualProblems { get; } = [];
    [ObservableProperty] public partial bool HasManualProblems { get; set; }
    [ObservableProperty] public partial int ProblemCount { get; set; }
    [ObservableProperty] public partial bool HasAnyProblem { get; set; }
    [ObservableProperty] public partial bool HasAiFindings { get; set; }
    private int _nextProblem;

    /// <summary>
    /// Every check result goes where it applies: under the heading of its section, or above the document when it concerns
    /// the manual as a whole. 下一处 walks through them in document order.
    /// </summary>
    private void ShowProblemsInPlace()
    {
        var bySection = ManualPreview.ToDictionary(s => s.Section.NodeId);
        foreach (var section in ManualPreview)
            section.Problems.Clear();
        ManualProblems.Clear();
        foreach (var issue in Issues)
        {
            if (issue.Issue.NodeId is int id && bySection.TryGetValue(id, out var section))
                section.Problems.Add(issue);
            else
                ManualProblems.Add(issue);
        }
        foreach (var section in ManualPreview)
            section.ProblemsChanged();
        HasManualProblems = ManualProblems.Count > 0;
        ProblemCount = Issues.Count;
        HasAnyProblem = Issues.Count > 0;
        HasAiFindings = _aiFindings.Count > 0;
        _nextProblem = 0;
    }

    /// <summary>The problems in document order: the manual's own first, then section by section.</summary>
    private IEnumerable<IssueViewModel> ProblemsInOrder() => ManualProblems.Concat(ManualPreview.SelectMany(s => s.Problems));

    /// <summary>Jumps to the next place that still needs a person.</summary>
    [RelayCommand]
    private void NextProblem()
    {
        var list = ProblemsInOrder().ToList();
        if (list.Count == 0)
            return;
        var problem = list[_nextProblem % list.Count];
        _nextProblem = (_nextProblem + 1) % list.Count;
        SelectedIssue = null;
        SelectedIssue = problem;
        Status = $"第 {list.IndexOf(problem) + 1}/{list.Count} 处：{problem.Message}";
    }

    /// <summary>Goes to the first problem that stops the Word (used when generating is blocked).</summary>
    private void GoToFirstBlocking()
    {
        var list = ProblemsInOrder().ToList();
        var first = list.FirstOrDefault(p => ReleaseRules.Blocks(p.Issue)) ?? list.FirstOrDefault();
        if (first is null)
            return;
        _nextProblem = (list.IndexOf(first) + 1) % list.Count;
        SelectedIssue = null;
        SelectedIssue = first;
    }

    /// <summary>Shown while the check results list Simplified characters.</summary>
    [ObservableProperty] public partial bool HasSimplifiedText { get; set; }

    /// <summary>Shown while some screen buttons have no description.</summary>
    [ObservableProperty] public partial bool HasUndescribedElements { get; set; }

    /// <summary>
    /// AI drafts for every button the label library and the manual could not explain. Drafts are saved with 【待確認】,
    /// so each one still has to be read before the Word can be released.
    /// </summary>
    [RelayCommand]
    private async Task DraftDescriptionsWithAi()
    {
        if (_services.Ai.Problem is { } problem)
        {
            await _services.Dialogs.ShowMessageAsync("尚未设置大模型", problem + "请在「设置」页填写大模型接口。");
            return;
        }
        if (!await EnsureEditorSavedAsync("AI 补齐说明前，要保存当前修改吗？"))
            return;
        IsAiBusy = true;
        Status = "AI 正在起草按钮说明…";
        var acceptProgress = true;
        try
        {
            var outcome = await _services.Ai.DraftScreenDescriptionsAsync(_manual, _services.Hmi.Screens(_manual), _services.Author,
                new Progress<string>(message => { if (acceptProgress) Status = message; }), beforeApply: async () =>
                {
                    if (!await EnsureEditorSavedAsync("应用 AI 说明前保存当前修改。"))
                        throw new InvalidOperationException("当前修改未能保存，AI 说明未应用。请先保存当前修改后再试。");
                });
            _manual = _services.Manuals.Load(_manual.Id)!;
            Rebuild();
            var parts = new List<string> { $"AI 起草了 {outcome.Filled} 个按钮说明（带【待確認】，请逐个核对后删除标记）" };
            if (outcome.StillMissing > 0) parts.Add($"还有 {outcome.StillMissing} 个需要手写");
            if (outcome.SharedSkipped > 0) parts.Add($"{outcome.SharedSkipped} 张共用画面请在章节库中补写");
            if (outcome.Failed.Count > 0) parts.Add($"{outcome.Failed.Count} 张画面起草失败：{outcome.Failed[0]}");
            Status = string.Join("；", parts) + "。";
        }
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            Status = "AI 补齐说明失败：" + AiErrors.Describe(ex);
        }
        finally
        {
            acceptProgress = false;
            IsAiBusy = false;
        }
    }

    [RelayCommand]
    private async Task ConvertToTraditional()
    {
        if (!await _services.Dialogs.ConfirmAsync("全部转为繁体",
                "把本手册的标题、章名和正文中的简体字转为繁体（人机画面文字和清单品名保持原样）。共用内容会一起转换，所有手册都显示繁体。继续？",
                "转换"))
            return;
        if (!await EnsureEditorSavedAsync("转换前，要保存当前修改吗？"))
            return;
        var changed = 0;
        if (await TryAsync(() => changed = _services.Manuals.ConvertToTraditional(_manual, _services.Author)))
        {
            ManualTitle = _manual.Title;
            Rebuild(SelectedNode?.Node);
            Status = changed == 0 ? "没有需要转换的内容。" : $"已转为繁体：{changed} 节内容。";
        }
    }

    // ---------- AI review ----------

    [RelayCommand]
    /// <summary>Rule checks only (missing content, Simplified text, other models…); the AI review is its own button.</summary>
    private async Task CheckManual()
    {
        if (!await EnsureEditorSavedAsync("检查手册前，要保存当前修改吗？")) return;
        RefreshLibrary();
        Rebuild();
        IsIssuesExpanded = true;
        GoToFirstBlocking();
        Status = IssueSummary + "。";
    }

    private static Issue AiIssue(AiFinding finding, int? nodeId)
    {
        var message = $"「{finding.Section}」{finding.Problem}";
        if (finding.Quote.Length > 0)
            message += $"　原文：「{finding.Quote}」";
        if (finding.Suggestion.Length > 0)
            message += $"　建议：{finding.Suggestion}";
        return new Issue(finding.Severity, "ai.review", message, nodeId ?? finding.NodeId);
    }

    /// <summary>Semantic proofreading of the whole manual; findings are listed with the completeness issues, marked "AI".</summary>
    [RelayCommand]
    private async Task ReviewWithAi()
    {
        if (_services.Ai.Problem is { } problem)
        {
            await _services.Dialogs.ShowMessageAsync("尚未设置大模型", problem + "请在「设置」页填写大模型接口。");
            return;
        }
        if (!await EnsureEditorSavedAsync("开始 AI 校对前，要保存当前修改吗？"))
            return;
        Rebuild(_editorNode);
        var checkedManual = _services.Manuals.Render(_manual).Manual;
        var fingerprint = SixChapterConflictChecks.Fingerprint(checkedManual);
        IsAiBusy = true;
        Status = "AI 正在校对全文…（较长的手册需要几分钟）";
        try
        {
            var findings = (await _services.Ai.ReviewAsync(_manual)).ToList();
            if (!await EnsureEditorSavedAsync("AI 校对期间编辑区有未保存的修改，显示结果前要保存吗？"))
            {
                Status = "AI 校对结果没有显示：编辑区有未保存的修改，请先保存（或放弃修改）后再校对一次。";
                return;
            }
            var current = _services.Manuals.Render(_manual).Manual;
            if (SixChapterConflictChecks.Fingerprint(current) != fingerprint)
            {
                Status = "内容在检查期间已变更，请对当前版本重新检查。";
                return;
            }
            _checkedFingerprint = fingerprint;
            _aiFindings = SixChapterConflictChecks.Locate(current, findings).ToList();
            Rebuild();
            Status = $"AI 检查完成，可定位意见 {_aiFindings.Count} 条。";
            if (findings.Count > _aiFindings.Count) Status += $"另有 {findings.Count - _aiFindings.Count} 条建议缺少可核对原文，请重新检查。";
        }
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            Status = "";
            await _services.Dialogs.ShowMessageAsync("AI 校对失败", AiErrors.Describe(ex));
        }
        finally
        {
            IsAiBusy = false;
        }
    }

    /// <summary>
    /// Asks which library modules to add, which sections do not fit the machine and what is missing; listed like review findings.
    /// </summary>
    [RelayCommand]
    private async Task SuggestWithAi()
    {
        if (_services.Ai.Problem is { } problem)
        {
            await _services.Dialogs.ShowMessageAsync("尚未设置大模型", problem + "请在「设置」页填写大模型接口。");
            return;
        }
        if (!await EnsureEditorSavedAsync("开始 AI 组装建议前，要保存当前修改吗？"))
            return;
        Rebuild(_editorNode);
        IsAiBusy = true;
        Status = "AI 正在根据机型资料与参考资料检查手册组成…";
        try
        {
            var suggestions = await _services.Ai.SuggestModulesAsync(_manual);
            if (!await EnsureEditorSavedAsync("AI 运行期间编辑区有未保存的修改，显示结果前要保存吗？"))
            {
                Status = "AI 组装建议没有显示：编辑区有未保存的修改，请先保存（或放弃修改）后再运行一次。";
                return;
            }
            _aiFindings = suggestions.Select(s => s.Kind switch
            {
                SuggestionKind.Add => new AiFinding(s.Title, "", $"建議加入此模組（可在左側模組庫搜尋 {s.Key}）：{s.Reason}", "", IssueSeverity.Info),
                SuggestionKind.Remove => new AiFinding(s.Title, "", $"可能不適用本機：{s.Reason}", "", IssueSeverity.Warning, s.NodeId),
                _ => new AiFinding("缺少內容", "", $"{s.Title}：{s.Reason}", "", IssueSeverity.Info),
            }).ToList();
            Rebuild();
            Status = suggestions.Count == 0
                ? "AI 组装建议：没有需要增删的内容。"
                : $"AI 组装建议：建议加入 {suggestions.Count(s => s.Kind == SuggestionKind.Add)} 个模块，{suggestions.Count(s => s.Kind == SuggestionKind.Remove)} 节可能不适用，{suggestions.Count(s => s.Kind == SuggestionKind.Missing)} 项缺少内容。";
        }
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            Status = "";
            await _services.Dialogs.ShowMessageAsync("AI 组装建议失败", AiErrors.Describe(ex));
        }
        finally
        {
            IsAiBusy = false;
        }
    }

    [RelayCommand]
    private async Task ClearAiFindings()
    {
        if (!await EnsureEditorSavedAsync("清除 AI 意见前，要保存当前修改吗？"))
            return;
        _aiFindings = [];
        Rebuild();
    }

    // ---------- editor ----------

    private async Task SwitchEditorAsync(NodeViewModel? target, int version)
    {
        if (target?.Node == _editorNode)
            return;
        if (HasPendingEdits)
        {
            // Leaving a section saves it; only a failed save keeps the user where they were.
            if (!await TryAsync(PersistEditor))
            {
                RestoreNodeSelection();
                return;
            }
            if (version != _switchVersion)
                return;
            // Saving rewrites the node rows, so the tree has to be rebuilt before showing the new node.
            Rebuild(target?.Node);
            return;
        }
        if (version == _switchVersion)
            LoadEditor(target);
    }

    /// <summary>Selects the node whose editor is still open again, after a cancelled switch.</summary>
    private void RestoreNodeSelection()
    {
        _suppressSelection = true;
        try
        {
            SelectedNode = _editorNode is null ? null
                : Roots.SelectMany(r => r.SelfAndDescendants()).FirstOrDefault(n => n.Node == _editorNode);
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void LoadEditor(NodeViewModel? target)
    {
        _editorNode = target?.Node;
        PreviewSection = target is not null && _sections.TryGetValue(target.Node.Id, out var section) ? section : null;

        if (target is null)
        {
            Editor = null;
            return;
        }
        if (target.IsChapter)
        {
            _sourceChapterTitle = target.Node.Title;
            _displayChapterTitle = PreviewSection?.Title ?? target.Node.Title;
            var chapter = target.Node;
            Editor = new ChapterEditorViewModel(chapter, _displayChapterTitle)
            {
                AddSectionCommand = new CommunityToolkit.Mvvm.Input.AsyncRelayCommand(() => AddSectionAsync(chapter)),
            };
            return;
        }
        if (_services.Manuals.LoadNodeContent(target.Node) is not { } content)
        {
            Editor = null;
            return;
        }

        var module = content.Module;
        var shared = _shared.Contains(module.Id);
        string info;
        if (ModuleResolver.RequiresCopyOnEdit(module, _lineage))
        {
            info = $"{OwnerLabel(module)}模块「{module.Key}」v{content.Version}。在这里修改并保存后，会为本机型建立独立版本，模块库中的原版本不受影响。";
            if (content.IsOutdated)
                info += $"模块库中已有 v{module.Version}，可点「更新到最新版」。";
        }
        else
        {
            info = module.BaseModuleId is null
                ? "本机型模块，保存后直接更新。"
                : $"本机型覆盖版本（来自模块库 v{module.BaseVersion}），保存后直接更新。";
        }
        var values = ManualRenderer.BuildVariables(_manual, _lineage,
            new RenderOptions { GlobalVariables = _services.Settings.GlobalVariables() });
        values[VariableCatalog.ManualTitle] = _savedManualTitle;
        // Shared text is saved into the library, so machine values shown in it must go back as their fields.
        Editor = new ModuleEditorViewModel(_services, module.Type, content.Title, content.Blocks.Select(b => b.Clone()),
            content.Condition, info, _lineage, module.Key, values, preserveAutomaticFields: shared);
    }

    /// <summary>Writes the open editor to the database without rebuilding. Returns true when something was saved.</summary>
    private bool PersistEditor()
    {
        var metadataChanged = ManualTitle != _savedManualTitle || ManualNo != _manual.ManualNo || ManualVersion != _manual.Version;
        if (metadataChanged)
        {
            if (string.IsNullOrWhiteSpace(ManualTitle)) throw new InvalidOperationException("手册名称不能为空。");
            var previous = (_manual.Title, _manual.ManualNo, _manual.Version);
            try
            {
                if (ManualTitle != _savedManualTitle) _manual.Title = ManualTitle.Trim();
                _manual.ManualNo = ManualNo.Trim();
                _manual.Version = ManualVersion.Trim();
                _services.Manuals.SaveStructure(_manual);
            }
            catch
            {
                (_manual.Title, _manual.ManualNo, _manual.Version) = previous;
                throw;
            }
            _savedManualTitle = ManualTitles.Resolve(_manual, _lineage, _services.Settings.GlobalVariables());
            ManualTitle = _savedManualTitle;
            ManualNo = _manual.ManualNo;
            ManualVersion = _manual.Version;
        }
        switch (Editor)
        {
            case ChapterEditorViewModel chapter when chapter.IsDirty:
                _aiFindings = [];
                var priorChapter = (chapter.Node.Title, chapter.Node.Numbered);
                try
                {
                    chapter.Node.Title = chapter.Title == _displayChapterTitle ? _sourceChapterTitle : chapter.Title.Trim();
                    chapter.Node.Numbered = chapter.Numbered;
                    _services.Manuals.SaveStructure(_manual);
                    chapter.AcceptSaved();
                }
                catch
                {
                    (chapter.Node.Title, chapter.Node.Numbered) = priorChapter;
                    throw;
                }
                return true;
            case ModuleEditorViewModel module when module.IsDirty && _editorNode is not null:
                _aiFindings = [];
                if (_editorNode.ModuleId is int sharedId && _shared.Contains(sharedId)
                    && _services.Library.Get(sharedId) is { } library)
                {
                    // Shared content is maintained once: every manual using it shows the change.
                    library.Title = module.BuildTitle();
                    library.Blocks = module.BuildBlocks();
                    library.Condition = module.BuildCondition();
                    _services.Manuals.SaveSharedContent(_manual, library, _services.Author, module.FilledValues);
                    Status = "共用内容已更新，所有使用它的手册都会显示新内容。";
                }
                else
                {
                    _services.Manuals.SaveNodeContent(_manual, _editorNode, module.BuildTitle(), module.BuildBlocks(), module.BuildCondition(), _services.Author,
                        module.FilledValues);
                }
                RefreshFilledData(module.FilledValues);
                module.IsDirty = false;
                return true;
            default:
                return metadataChanged;
        }
    }

    /// <summary>Filled values go to their manual, machine or company owner; only then is the editor marked saved.</summary>
    private void SaveFilledData(IReadOnlyDictionary<string, string> filled)
    {
        if (filled.Count == 0) return;
        _services.Fields.Save(_manual, filled);
        RefreshFilledData(filled);
    }

    private void RefreshFilledData(IReadOnlyDictionary<string, string> filled)
    {
        if (filled.Count == 0) return;
        ManualNo = _manual.ManualNo;
        ManualVersion = _manual.Version;
        _savedManualTitle = ManualTitles.Resolve(_manual, _services.Machines.Lineage(_manual.MachineId), _services.Settings.GlobalVariables());
        ManualTitle = _savedManualTitle;
        _lineage = _services.Machines.Lineage(_manual.MachineId);
        Status = $"已填写 {string.Join("、", filled.Keys)}，相关资料已更新。";
        MachineLabel = $"{_lineage.Machine.Code}  {_lineage.Machine.Name}";
        OnPropertyChanged(nameof(MachineLabel));
    }

    /// <summary>
    /// Supply, air pressure or model written differently in several places: the person names the right value once, decides
    /// per spelling whether it becomes the machine's variable or stays (another circuit, a part), and everything is changed
    /// at once, shared sections included.
    /// </summary>
    [RelayCommand]
    private async Task UnifyIssue(IssueViewModel? issue)
    {
        if (issue?.UnifyKind is not { } kind || !await EnsureEditorSavedAsync("统一前，要保存当前修改吗？"))
            return;
        if (_services.Machines.Get(_manual.MachineId) is not { } machine)
            return;
        var values = _services.Profile.Scan(_manual, kind);
        if (values.Count == 0)
        {
            Status = "没有找到需要统一的写法。";
            return;
        }
        var name = VariableDetector.VariableOf(kind);
        string? target = null;
        if (kind != VariableDetector.Kind.Model)
        {
            var suggested = values.FirstOrDefault(v => v.Text.Contains('相'))?.Text ?? values[0].Text;
            if (await _services.Dialogs.AskAsync($"本机型 {machine.Code} 的「{name}」是什么？（存入机型资料，改过的地方一起更新）", name, suggested)
                is not { Text: { Length: > 0 } typed })
                return;
            target = typed.Trim();
        }
        var keys = new HashSet<string>();
        foreach (var value in values)
        {
            var where = string.Join("、", value.Sections.Take(6)) + (value.Sections.Count > 6 ? "…" : "");
            var question = kind == VariableDetector.Kind.Model
                ? $"要改为本机型 {machine.Code}（{{{name}}}）吗？"
                : $"要改为本机型的{name}「{target}」（{{{name}}}）吗？";
            if (await _services.Dialogs.ConfirmAsync($"统一「{value.Text}」",
                    $"「{value.Text}」出现 {value.Count} 处：{where}\n\n{question}\n点「取消」表示它另有用途，保持不变。", "改为统一值"))
                keys.Add(value.Key);
        }
        ProfileUnifyResult? result = null;
        if (!await TryAsync(() => result = _services.Profile.Apply(_manual, kind, keys, target, _services.Author)))
            return;
        _lineage = _services.Machines.Lineage(_manual.MachineId);
        _aiFindings = [];
        Rebuild(_editorNode);
        Status = $"已统一{name}：改了 {result!.Replacements} 处（{result.Modules} 个小节），清除待确认提示 {result.Notices} 条。"
            + (target is null ? "" : $"「{target}」已存入机型资料。");
    }

    [RelayCommand]
    private async Task SaveEditor()
    {
        var before = Status;
        if (await TryAsync(PersistEditor))
        {
            Rebuild(_editorNode);
            if (Status == before)
                Status = "已保存。";
        }
    }

    [RelayCommand]
    private void DiscardEditor() => LoadEditor(SelectedNode);

    // ---------- structure commands ----------

    private (ManualNode? Parent, int Index) InsertionPoint()
    {
        if (SelectedNode?.Node is not { } node)
            return (null, _manual.Roots.Count());
        if (node.Kind == NodeKind.Chapter)
            return (node, node.Children.Count);
        return (node.Parent, ManualTree.Siblings(_manual, node.Parent).ToList().IndexOf(node) + 1);
    }

    private (ManualNode? Parent, int Index) DropPoint(NodeViewModel? target, DropPlacement placement)
    {
        if (target is null)
            return (null, _manual.Roots.Count());
        var node = target.Node;
        if (placement == DropPlacement.Inside && node.Kind == NodeKind.Chapter)
            return (node, node.Children.Count);
        var index = ManualTree.Siblings(_manual, node.Parent).ToList().IndexOf(node);
        return (node.Parent, placement == DropPlacement.Before ? index : index + 1);
    }

    [RelayCommand]
    private async Task InsertModule()
    {
        if (SelectedLibraryItem is not { } item)
        {
            Status = "请先在左侧模块库中选择一个模块。";
            return;
        }
        if (!await EnsureEditorSavedAsync("插入模块前，要保存编辑区中未保存的修改吗？"))
            return;
        var (parent, index) = InsertionPoint();
        await InsertModuleAtAsync(item.Module.Id, parent, index);
    }

    public async Task DropModuleAsync(int moduleId, NodeViewModel? target, DropPlacement placement)
    {
        if (!await EnsureEditorSavedAsync("插入模块前，要保存编辑区中未保存的修改吗？"))
            return;
        var (parent, index) = DropPoint(target, placement);
        await InsertModuleAtAsync(moduleId, parent, index);
    }

    private async Task InsertModuleAtAsync(int moduleId, ManualNode? parent, int index)
    {
        ManualNode? node = null;
        if (await TryAsync(() => node = _services.Manuals.AddLibraryModule(_manual, parent, index, moduleId)))
            Rebuild(node);
    }

    public async Task DropNodeAsync(NodeViewModel source, NodeViewModel? target, DropPlacement placement)
    {
        if (target is not null && source.SelfAndDescendants().Contains(target))
            return;
        if (!await EnsureEditorSavedAsync("调整结构前，要保存编辑区中未保存的修改吗？"))
            return;
        var (parent, index) = DropPoint(target, placement);
        if (await TryAsync(() => ManualTree.Move(_manual, source.Node, parent, index)))
            SaveAndRebuild(source.Node);
    }

    [RelayCommand]
    private async Task AddChapter()
    {
        if (await _services.Dialogs.AskAsync("新增章节", "章节标题") is not { } form)
            return;
        if (!await EnsureEditorSavedAsync("新增章节前，要保存编辑区中未保存的修改吗？"))
            return;
        var (parent, index) = InsertionPoint();
        ManualNode? node = null;
        if (await TryAsync(() => node = ManualTree.AddChapter(_manual, parent, form.Text, index: index)))
            SaveAndRebuild(node);
    }

    [RelayCommand]
    private async Task NewModule()
    {
        var (parent, index) = InsertionPoint();
        await AddSectionAsync(parent, index);
    }

    /// <summary>Adds a section at the end of <paramref name="chapter"/> and opens it for writing.</summary>
    internal Task AddSectionAsync(ManualNode chapter) => AddSectionAsync(chapter, chapter.Children.Count);

    /// <summary>
    /// Adds a section of body text and opens it in place, ready to type. Only a title is asked for: tables, pictures and
    /// screens are added inside the section with 添加内容, so the employee never picks a module type.
    /// </summary>
    private async Task AddSectionAsync(ManualNode? parent, int index)
    {
        if (!await EnsureEditorSavedAsync("新增一节前，要保存当前修改吗？"))
            return;
        // Left blank, the section takes the chapter title and becomes the chapter's own text: no 「2.1」 heading of its own.
        if (await _services.Dialogs.AskOptionalTextAsync("新增一节", "节标题（留空则直接作为本章正文）", "") is not { } form)
            return;
        var title = string.IsNullOrWhiteSpace(form.Text) ? parent?.Title ?? "新的一节" : form.Text.Trim();
        ManualNode? node = null;
        if (!await TryAsync(() => node = _services.Manuals.AddNewModule(_manual, parent, index, ModuleType.Text, title, _services.Author)))
            return;
        Rebuild(node);
        await BeginPreviewEditAsync(node!.Id);
        Status = $"已新增「{title}」，直接输入正文，离开本节时自动保存。";
    }

    /// <summary>Writing into an empty chapter from the document: the same as 新增一节 under that chapter.</summary>
    internal Task AddSectionToChapterAsync(int chapterNodeId) =>
        _manual.Nodes.FirstOrDefault(n => n.Id == chapterNodeId && n.Kind == NodeKind.Chapter) is { } chapter
            ? AddSectionAsync(chapter)
            : Task.CompletedTask;

    [RelayCommand]
    private async Task RemoveNode()
    {
        if (SelectedNode is not { } selected)
            return;
        var extra = selected.Children.Count > 0 ? $"，以及其下 {selected.Children.Count} 个子项" : "";
        if (!await _services.Dialogs.ConfirmAsync("移除", $"从手册中移除「{selected.Title}」{extra}？模块库中的模块不会被删除。", "移除"))
            return;
        if (!await EnsureEditorSavedAsync("移除前，要保存编辑区中未保存的修改吗？"))
            return;
        var next = selected.Parent?.Node;
        if (await TryAsync(() => ManualTree.Remove(_manual, selected.Node)))
            SaveAndRebuild(next);
    }

    [RelayCommand]
    private Task MoveUp() => StructureOpAsync(ManualTree.MoveUp);

    [RelayCommand]
    private Task MoveDown() => StructureOpAsync(ManualTree.MoveDown);

    [RelayCommand]
    private Task Indent() => StructureOpAsync(ManualTree.Indent);

    [RelayCommand]
    private Task Outdent() => StructureOpAsync(ManualTree.Outdent);

    private async Task StructureOpAsync(Func<Manual, ManualNode, bool> operation)
    {
        if (SelectedNode?.Node is not { } node)
            return;
        if (!await EnsureEditorSavedAsync("调整结构前，要保存编辑区中未保存的修改吗？"))
            return;
        if (operation(_manual, node))
            SaveAndRebuild(node);
    }

    private void SaveAndRebuild(ManualNode? select)
    {
        _services.Manuals.SaveStructure(_manual);
        Rebuild(select);
    }

    [RelayCommand]
    private async Task UpdateToLatest()
    {
        if (SelectedNode?.Node is not { } node)
            return;
        if (!await EnsureEditorSavedAsync("更新版本前，要保存编辑区中未保存的修改吗？"))
            return;
        if (await TryAsync(() => _services.Manuals.UpdateToLatest(_manual, node)))
            Rebuild(node);
    }

    [RelayCommand]
    private async Task ConvertToLocal()
    {
        if (SelectedNode is not { IsChapter: false } selected)
            return;
        if (!await _services.Dialogs.ConfirmAsync("转为本地内容",
                $"为「{selected.Title}」建立一份本机型专用的副本，之后与模块库完全脱钩，库更新也不会再提示。继续？"))
            return;
        if (!await EnsureEditorSavedAsync("转为本地内容前，要保存编辑区中未保存的修改吗？"))
            return;
        if (await TryAsync(() => _services.Manuals.ConvertToLocal(_manual, selected.Node, _services.Author)))
            Rebuild(selected.Node);
    }

    [RelayCommand]
    private async Task RevertToLibrary()
    {
        if (SelectedNode is not { IsChapter: false } selected)
            return;
        if (!await _services.Dialogs.ConfirmAsync("还原为模块库版本", $"放弃「{selected.Title}」的本机型修改，改回使用模块库中的版本？"))
            return;
        if (!await EnsureEditorSavedAsync("还原前，要保存编辑区中未保存的修改吗？"))
            return;
        var reverted = false;
        if (await TryAsync(() => { reverted = _services.Manuals.RevertToLibrary(_manual, selected.Node); }))
        {
            Status = reverted ? "已还原为模块库版本。" : "此节点不是从模块库覆盖而来，无法还原。";
            Rebuild(selected.Node);
        }
    }

    /// <summary>Imports an ERP BOM (.xlsx) into one of the machine's BOM modules and makes sure the manual shows it.</summary>
    [RelayCommand]
    private async Task ImportBom()
    {
        if (await _services.Dialogs.PickFileAsync("选择 BOM（Excel）", "Excel 文件", ["*.xlsx", "*.xlsm"]) is not { } path)
            return;
        if (!await EnsureEditorSavedAsync("导入 BOM 前，要保存编辑区中未保存的修改吗？"))
            return;
        BomTable table;
        try
        {
            table = BomImporter.Read(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            UiLog.Failure(ex);
            await _services.Dialogs.ShowMessageAsync("无法读取 BOM", ex.Message);
            return;
        }

        var machineId = _lineage.Machine.Id;
        var existing = _services.Import.MachineBomModules(machineId);
        var choices = existing.Select(m => new Choice($"替换「{m.Title}」（新版本）", m.Key)).ToList();
        foreach (var (key, name) in new[] { ("bom.mechanical", "機構件清單"), ("bom.electrical", "電料清單") })
            if (existing.All(m => m.Key != key))
                choices.Add(new Choice($"新建「{name}」", key));
        choices.Add(new Choice("新建其他清单…", ""));
        if (await _services.Dialogs.AskAsync("导入 BOM", null, "", $"读取到 {table.Rows.Count} 行（工作表「{table.Sheet}」，列：{string.Join("、", table.Header)}）。导入到：", choices) is not { } target)
            return;

        var targetKey = (string)target.Choice!;
        var title = existing.FirstOrDefault(m => m.Key == targetKey)?.Title
            ?? (targetKey == "bom.mechanical" ? "機構件清單" : targetKey == "bom.electrical" ? "電料清單" : null);
        if (targetKey.Length == 0)
        {
            if (await _services.Dialogs.AskAsync("新建清单", "清单标题", "外購件清單") is not { } named)
                return;
            title = named.Text;
            targetKey = $"bom.{Guid.NewGuid():N}"[..12];
        }

        Module? module = null;
        if (!await TryAsync(() => module = _services.Import.ImportBom(machineId, table, targetKey, title!, _services.Author)))
            return;

        _manual = _services.Manuals.Load(_manual.Id)!;

        ManualNode? node = _manual.Nodes.FirstOrDefault(n => n.ModuleId == module!.Id);
        if (node is null)
        {
            var bomNode = _manual.Nodes.FirstOrDefault(n => n.ModuleId is int id && _modules.TryGetValue(id, out var m) && m.Type == ModuleType.Bom);
            var parent = bomNode?.Parent;
            node = ManualTree.AddModule(_manual, parent, module!, index: bomNode is null ? null : ManualTree.Siblings(_manual, parent).Count);
            _services.Manuals.SaveStructure(_manual);
        }

        var mechanisms = BomImporter.Mechanisms(table);
        if (mechanisms.Count > 0 && !mechanisms.SequenceEqual(_lineage.Machine.Mechanisms)
            && await _services.Dialogs.ConfirmAsync("更新机构清单", $"BOM 中有 {mechanisms.Count} 个机构：\n{string.Join("、", mechanisms)}\n\n用它更新机型资料中的机构清单吗？", "更新"))
        {
            var machine = _services.Machines.Get(machineId)!;
            machine.Mechanisms = [.. mechanisms];
            _services.Machines.Save(machine);
        }
        Rebuild(node);
        Status = $"已导入 BOM：{table.Rows.Count} 行 → 「{module!.Title}」v{module.Version}。";
    }

    // ---------- manual-level commands ----------

    [RelayCommand]
    private async Task SaveInfo()
    {
        if (!await EnsureEditorSavedAsync("保存手册信息前，要保存编辑区中未保存的修改吗？"))
            return;
        if (ManualTitle != _savedManualTitle) _manual.Title = ManualTitle.Trim();
        _manual.ManualNo = ManualNo.Trim();
        _manual.Version = ManualVersion.Trim();
        if (await TryAsync(() => _services.Manuals.SaveStructure(_manual)))
        {
            Rebuild();
            Status = "手册信息已保存。";
        }
    }

    [RelayCommand]
    private async Task Check()
    {
        if (!await EnsureEditorSavedAsync("检查前要保存当前修改吗？"))
            return;
        RefreshLibrary();
        Rebuild();
        Status = IssueSummary;
    }

    /// <summary>Shows what this machine's copy changed against the library version (or what the library changed since).</summary>
    [RelayCommand]
    private async Task CompareWithLibrary()
    {
        if (SelectedNode?.Node is not { ModuleId: not null } node)
            return;
        if (_services.Manuals.LibraryOrigin(node) is not { } origin)
        {
            await _services.Dialogs.ShowMessageAsync("没有库版本", "这一节不是由模块库的模块改出来的本机型版本，没有可以对比的库版本。");
            return;
        }
        var library = origin.Library;
        (string Title, List<Core.Content.Block> Blocks, int Version) compareTo = (library.Title, library.Blocks, library.Version);
        if (origin.BasedOn is { } basedOn)
        {
            compareTo = (basedOn.Title, basedOn.Blocks, basedOn.Version);
            if (basedOn.Version != library.Version)
            {
                List<Choice> choices =
                [
                    new($"建立副本时的库版本 v{basedOn.Version}（看本机型改了什么）", "base"),
                    new($"库中最新的 v{library.Version}（看库后来又改了什么）", "latest"),
                ];
                if (await _services.Dialogs.AskAsync("与库版本对比", null, "", "和哪个库版本对比？", choices) is not { } answer)
                    return;
                if (answer.Choice as string == "latest")
                    compareTo = (library.Title, library.Blocks, library.Version);
            }
        }
        var diff = TextDiff.Lines(TextDiff.ModuleLines(compareTo.Title, compareTo.Blocks), TextDiff.ModuleLines(origin.Copy.Title, origin.Copy.Blocks));
        var unsaved = HasPendingEdits ? "（编辑区中尚未保存的修改不在对比中）" : "";
        await _services.Dialogs.ShowDiffAsync($"与库版本对比：{origin.Copy.Title}",
            $"红色：库版本 v{compareTo.Version} 有、本机型版本没有；绿色：本机型版本新增。{unsaved}", diff);
    }

    /// <summary>Lists the formal releases and exports one again exactly as it was released.</summary>
    [RelayCommand]
    private async Task ShowReleases()
    {
        var releases = _services.Manuals.Releases(_manual.Id);
        if (releases.Count == 0)
        {
            await _services.Dialogs.ShowMessageAsync("发行记录",
                "这本手册还没有正式发行过。用「导出正式版」发行后，每次发行都会记在这里，以后可以重新导出当时的内容。");
            return;
        }
        var choices = releases.Select(r =>
        {
            var note = r.Note ?? "";
            if (note.StartsWith(ReleaseRules.FormalNotePrefix, StringComparison.Ordinal))
                note = note[ReleaseRules.FormalNotePrefix.Length..];
            return new Choice($"v{r.Version}　{r.CreatedAt:yyyy-MM-dd HH:mm}　{note.Trim()}", r);
        }).ToList();
        if (await _services.Dialogs.AskAsync("发行记录", null, "",
                $"共发行 {releases.Count} 次。选择一次，重新导出当时发行的内容（之后对手册的修改不会带进去）：", choices) is not { Choice: ManualSnapshot release })
            return;

        var manual = ManualService.ReadSnapshot(release);
        var name = $"{manual.Title} v{release.Version}（{release.CreatedAt:yyyyMMdd} 发行）.docx";
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        if (await _services.Dialogs.SaveWordAsync(name, _services.Paths.ExportsDir) is not { } path)
            return;
        var assets = _services.Assets;
        var logo = _services.Settings.Get(SettingKeys.CoverLogo);
        var options = new ExportOptions
        {
            TemplatePath = _services.Settings.Get(SettingKeys.WordTemplate),
            CoverLogoPath = assets.Exists(logo) ? assets.GetPath(logo!) : null,
            ResolveAsset = asset => assets.Exists(asset) ? assets.GetPath(asset) : null,
        };
        if (!await TryAsync(() => DocxExporter.Export(manual, path, options)))
            return;
        Status = $"已重新导出 {release.CreatedAt:yyyy-MM-dd} 发行的 v{release.Version}：{Path.GetFileName(path)}";
        if (await _services.Dialogs.ConfirmAsync("导出完成", $"已导出：{Path.GetFileName(path)}{Environment.NewLine}{Environment.NewLine}现在打开吗？", "打开"))
            _services.Dialogs.OpenWithShell(path);
    }

    [RelayCommand]
    private Task ExportDraft() => ExportAsync(formal: false);

    [RelayCommand]
    private Task ExportFormal() => ExportAsync(formal: true);

    /// <summary>
    /// A draft is marked as such on the cover and every page header and can always be exported. A formal version must pass
    /// <see cref="ReleaseRules"/>, is checked against earlier releases of the same version number and is kept as a snapshot.
    /// </summary>
    private async Task ExportAsync(bool formal)
    {
        if (!await EnsureEditorSavedAsync("导出前要保存当前修改吗？"))
            return;
        Rebuild();

        var kind = formal ? "正式版" : "草稿";
        IReadOnlyList<string> languages = [ManualLanguages.Source];
        var renders = languages.ToDictionary(l => l, _ => _services.Manuals.Render(_manual));
        var issues = renders.Values.SelectMany(r => r.Issues).ToList();
        issues.AddRange(SixChapterConflictChecks.Check(renders[ManualLanguages.Source].Manual)
            .Where(f => f.Severity == IssueSeverity.Error)
            .Select(f => new Issue(IssueSeverity.Error, "module.empty", f.Section + " " + f.Problem, f.NodeId)));

        if (formal)
        {
            var blocking = issues.Where(ReleaseRules.Blocks).Select(i => i.Message).Distinct().ToList();
            if (blocking.Count > 0)
            {
                // Go to the first one; every item is marked where it applies. No draft is offered: the user fixes
                // the items and generates the Word again.
                IsIssuesExpanded = true;
                GoToFirstBlocking();
                await _services.Dialogs.ShowMessageAsync("还不能生成 Word",
                    $"还有 {blocking.Count} 项要处理，已标在正文对应位置，按「下一处」逐个处理：\n"
                    + string.Join("\n", blocking.Take(8).Select(m => "· " + m)) + (blocking.Count > 8 ? "\n……" : ""));
                return;
            }
            var warnings = issues.Where(ReleaseRules.NeedsConfirmation).Select(i => i.Message).Distinct().ToList();
            if (warnings.Count > 0 && !await _services.Dialogs.ConfirmAsync("正式版导出前确认",
                    $"以下 {warnings.Count} 项不阻止发行，请确认已经核对过：\n"
                    + string.Join("\n", warnings.Take(10).Select(m => "· " + m)) + (warnings.Count > 10 ? "\n……" : ""),
                    "已核对，导出"))
                return;
            var earlier = _services.Manuals.Snapshots(_manual.Id)
                .Where(s => s.Version == _manual.Version && s.Note?.StartsWith(ReleaseRules.FormalNotePrefix, StringComparison.Ordinal) == true)
                .MinBy(s => s.CreatedAt);
            if (earlier is not null && !await _services.Dialogs.ConfirmAsync("版本号",
                    $"版本 {_manual.Version} 已于 {earlier.CreatedAt:yyyy-MM-dd HH:mm} 正式发行过。同一个版本号却内容不同会造成混淆，"
                    + $"建议先在「手册信息」中修改版本号并保存。\n\n仍用版本 {_manual.Version} 发行吗？", "仍然发行"))
                return;
        }

        string FileName(string language)
        {
            var name = $"{renders[language].Manual.Title} v{_manual.Version}"
                + (formal ? "" : "（草稿）") + ".docx";
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name;
        }

        string? folder = null;
        string? single = null;
        if (languages.Count == 1)
            single = await _services.Dialogs.SaveWordAsync(FileName(languages[0]), _services.Paths.ExportsDir);
        else
            folder = await _services.Dialogs.PickFolderAsync("选择导出文件夹", _services.Paths.ExportsDir);
        if (single is null && folder is null)
            return;

        var finalPaths = languages.Select(language => single ?? Path.Combine(folder!, FileName(language))).ToList();
        var destination = Path.GetDirectoryName(finalPaths[0])!;
        var stagingDirectory = Path.Combine(destination, $".manualstudio-export-{Guid.NewGuid():N}");
        var written = new List<string>();
        var snapshots = 0;
        var preserveRecoveryDirectory = false;
        try
        {
            Directory.CreateDirectory(stagingDirectory);
            var pending = new List<PendingExport>();
            var assets = _services.Assets;
            var logo = _services.Settings.Get(SettingKeys.CoverLogo);
            for (var i = 0; i < languages.Count; i++)
            {
                var language = languages[i];
                var staged = Path.Combine(stagingDirectory, $"{i:D2}-{Path.GetFileName(finalPaths[i])}");
                var options = new ExportOptions
                {
                    TemplatePath = _services.Settings.Get(SettingKeys.WordTemplate),
                    CoverLogoPath = assets.Exists(logo) ? assets.GetPath(logo!) : null,
                    ResolveAsset = name => assets.Exists(name) ? assets.GetPath(name) : null,
                    Draft = !formal,
                };
                DocxExporter.Export(renders[language].Manual, staged, options);
                pending.Add(new PendingExport(language, staged, finalPaths[i]));
            }

            Action? afterPublish = null;
            if (formal)
            {
                afterPublish = () => _services.Manuals.CreateSnapshots(_manual, pending.Select(export =>
                    (Manual: renders[export.Language].Manual,
                     Note: (string?)$"{ReleaseRules.FormalNotePrefix} {export.Language}：{Path.GetFileName(export.FinalPath)}")).ToList());
            }
            PublishExports(pending, stagingDirectory, afterPublish);
            written.AddRange(pending.Select(p => p.FinalPath));
            snapshots = formal ? pending.Count : 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            if (ex is ExportRecoveryException recovery)
            {
                preserveRecoveryDirectory = true;
                var possible = recovery.PossiblyPublishedFiles.Count == 0
                    ? "没有确认仍为新版本的文件"
                    : "可能仍为新版本：" + string.Join("、", recovery.PossiblyPublishedFiles.Select(Path.GetFileName));
                var backups = recovery.BackupFiles.Count == 0
                    ? "没有待恢复的旧文件备份"
                    : "旧文件备份：" + string.Join("、", recovery.BackupFiles);
                Status = $"导出未完成，文件恢复也未完全成功。{possible}；{backups}。恢复目录已保留：{recovery.RecoveryDirectory}。"
                    + (formal ? "发行快照未写入。" : "")
                    + $"请不要删除该目录，联系维护人员处理。错误：{string.Join("；", recovery.RollbackErrors)}";
            }
            else
            {
                Status = "导出未完成：没有发布新文件；原有同名文件未改动或已恢复。"
                    + (formal ? "发行快照未写入。" : "") + " " + ex.Message;
            }
            await _services.Dialogs.ShowMessageAsync("导出未完成", Status);
            return;
        }
        finally
        {
            try
            {
                if (!preserveRecoveryDirectory && Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                UiLog.Failure(ex);
            }
        }

        var remaining = issues.Count(i => i.Severity != IssueSeverity.Info);
        Status = formal
            ? $"已导出正式版 v{_manual.Version}：{written.Count} 个文件，已记录发行快照。"
            : $"已导出草稿：{written.Count} 个文件（封面和每页页眉标有「草稿」）" + (remaining > 0 ? $"，检查结果中还有 {remaining} 个问题。" : "。");
        var target = single ?? folder!;
        var files = string.Join(Environment.NewLine, written.Select(Path.GetFileName));
        if (await _services.Dialogs.ConfirmAsync("导出完成", $"已导出：{Environment.NewLine}{files}{Environment.NewLine}{Environment.NewLine}现在打开吗？", "打开"))
            _services.Dialogs.OpenWithShell(target);
    }

    /// <summary>
    /// Publishes a complete set only after every Word file was generated. Existing files are kept in the staging directory
    /// until all replacements succeed, so a publishing error restores the previous set.
    /// </summary>
    internal static void PublishExports(IReadOnlyList<PendingExport> exports, string stagingDirectory, Action? afterPublish = null)
    {
        var backupDirectory = Path.Combine(stagingDirectory, "previous");
        Directory.CreateDirectory(backupDirectory);
        try
        {
            for (var i = 0; i < exports.Count; i++)
            {
                var export = exports[i];
                if (File.Exists(export.FinalPath))
                {
                    export.BackupPath = Path.Combine(backupDirectory, $"{i:D2}.bak");
                    File.Move(export.FinalPath, export.BackupPath);
                }
                File.Move(export.StagedPath, export.FinalPath);
                export.Published = true;
            }
            afterPublish?.Invoke();
        }
        catch (Exception cause)
        {
            var rollbackErrors = new List<string>();
            foreach (var export in exports.Reverse())
            {
                if (export.Published)
                {
                    try
                    {
                        if (File.Exists(export.FinalPath))
                            File.Delete(export.FinalPath);
                        export.Published = false;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        rollbackErrors.Add($"无法移除新文件「{Path.GetFileName(export.FinalPath)}」：{ex.Message}");
                    }
                }
                if (!export.Published && export.BackupPath is { } backup && File.Exists(backup))
                {
                    try
                    {
                        File.Move(backup, export.FinalPath);
                        export.BackupPath = null;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        rollbackErrors.Add($"无法恢复旧文件「{Path.GetFileName(export.FinalPath)}」：{ex.Message}");
                    }
                }
            }
            if (rollbackErrors.Count > 0)
            {
                throw new ExportRecoveryException(
                    stagingDirectory,
                    exports.Where(e => e.Published).Select(e => e.FinalPath).ToList(),
                    exports.Select(e => e.BackupPath).OfType<string>().Where(File.Exists).ToList(),
                    rollbackErrors,
                    cause);
            }
            throw;
        }
    }

    [RelayCommand]
    private async Task SaveAsTemplate()
    {
        if (await _services.Dialogs.AskAsync("另存为骨架", "骨架名称", $"{_lineage.Machine.Code} 骨架") is not { } form)
            return;
        if (!await EnsureEditorSavedAsync("另存为骨架前，要保存编辑区中未保存的修改吗？"))
            return;
        if (await TryAsync(() => _services.Manuals.SaveAsTemplate(_manual, form.Text, $"由手册「{_manual.Title}」另存")))
            Status = $"已保存骨架「{form.Text}」，新建手册时可以选用。";
    }

    [RelayCommand]
    private async Task Back()
    {
        if (await ConfirmLeaveAsync())
            _main.ShowManuals();
    }

    /// <summary>Offers to save pending edits before leaving the workbench.</summary>
    public Task<bool> ConfirmLeaveAsync() =>
        PendingEdits.ResolveAsync(_services.Dialogs, this, "离开工作台前，要保存当前修改吗？");

    /// <summary>
    /// Saves open edits before an action that rebuilds the editor from the database. No question is asked: the workbench
    /// saves by itself. False means the save failed (the message was shown) and the caller must not continue.
    /// </summary>
    private async Task<bool> EnsureEditorSavedAsync(string reason) =>
        !HasUnsavedChanges || await TryAsync(PersistEditor);

    private async Task<bool> TryAsync(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            await _services.Dialogs.ShowMessageAsync("操作失败", ex.Message);
            return false;
        }
    }

    /// <summary>True only when the action ran without error and returned true.</summary>
    private async Task<bool> TryAsync(Func<bool> action)
    {
        var result = false;
        return await TryAsync(() => { result = action(); }) && result;
    }
}
