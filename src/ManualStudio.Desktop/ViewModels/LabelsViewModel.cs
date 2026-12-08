using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.AI;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

public sealed partial class PatternRowViewModel : ViewModelBase
{
    public PatternRowViewModel(LabelPattern pattern)
    {
        Priority = pattern.Priority;
        Regex = pattern.Regex;
        Template = pattern.Template;
        Kind = Labels.ElementKinds.First(c => (ElementKind)c.Value == pattern.Kind);
    }

    public IReadOnlyList<Choice> Kinds => Labels.ElementKinds;

    [ObservableProperty] public partial int Priority { get; set; }
    [ObservableProperty] public partial string Regex { get; set; }
    [ObservableProperty] public partial string Template { get; set; }
    [ObservableProperty] public partial Choice Kind { get; set; }

    public LabelPattern ToPattern() => new() { Priority = Priority, Regex = Regex, Template = Template, Kind = (ElementKind)Kind.Value };
}

public sealed class LabelAuditRowViewModel(LabelAuditFinding finding, string labels)
{
    public LabelAuditFinding Finding { get; } = finding;
    public string Labels { get; } = labels;
    public string Problem => Finding.Problem;
    public string Suggestion => Finding.Suggestion.Length == 0 ? "" : "建议：" + Finding.Suggestion;
}

/// <summary>The label library (释义库): fixed explanations of screen texts, sentence templates and the OCR ignore list.</summary>
public sealed partial class LabelsViewModel(AppServices services) : ViewModelBase, IActivatable, IUnsavedWork
{
    private const string GroupToken = "{group}";
    private const string GroupDisplay = "当前机构";
    private static readonly IReadOnlyDictionary<string, string> GroupDisplayValues =
        new Dictionary<string, string> { ["group"] = GroupDisplay };
    private LabelEntry? _entry;
    private string _snapshot = "";
    private string _patternsSnapshot = "";
    private string _ocrIgnoreSnapshot = "";
    private bool _suppressSelection;

    public ObservableCollection<LabelEntry> Entries { get; } = [];
    public ObservableCollection<LabelHistory> History { get; } = [];
    public ObservableCollection<PatternRowViewModel> Patterns { get; } = [];
    public ObservableCollection<Choice> MachineChoices { get; } = [];
    public ObservableCollection<LabelAuditRowViewModel> AuditFindings { get; } = [];
    public IReadOnlyList<Choice> Kinds => Labels.ElementKinds;
    public IReadOnlyList<Choice> Scopes { get; } = [new Choice("内建（全公司）", ModuleScope.Builtin), new Choice("仅某机型", ModuleScope.Machine)];

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial LabelEntry? SelectedEntry { get; set; }
    [ObservableProperty] public partial bool HasEntry { get; set; }
    [ObservableProperty] public partial string Label { get; set; } = "";
    [ObservableProperty] public partial string AliasesText { get; set; } = "";
    [ObservableProperty] public partial Choice? Kind { get; set; }
    [ObservableProperty] public partial string Description { get; set; } = "";
    [ObservableProperty] public partial bool HasAutomaticGroup { get; set; }
    [ObservableProperty] public partial string LabelEn { get; set; } = "";
    [ObservableProperty] public partial Choice? Scope { get; set; }
    [ObservableProperty] public partial Choice? Machine { get; set; }
    [ObservableProperty] public partial string Notes { get; set; } = "";
    [ObservableProperty] public partial PatternRowViewModel? SelectedPattern { get; set; }
    [ObservableProperty] public partial string TestLabel { get; set; } = "";
    [ObservableProperty] public partial string TestGroup { get; set; } = "";
    [ObservableProperty] public partial string TestResult { get; set; } = "";
    [ObservableProperty] public partial string OcrIgnoreText { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string Count { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMainTab))]
    public partial int TabIndex { get; set; }

    /// <summary>True on the everyday label list; the maintenance tools are reached through one menu instead of tabs.</summary>
    public bool IsMainTab => TabIndex == 0;

    [RelayCommand]
    private void ShowTab(string index) => TabIndex = int.Parse(index, System.Globalization.CultureInfo.InvariantCulture);
    [ObservableProperty] public partial bool IsAuditing { get; set; }
    [ObservableProperty] public partial string AuditStatus { get; set; } = "";
    [ObservableProperty] public partial LabelAuditRowViewModel? SelectedFinding { get; set; }

    public void Activate()
    {
        MachineChoices.Clear();
        foreach (var machine in services.Machines.List())
            MachineChoices.Add(new Choice(machine.Code, machine.Id));
        Patterns.Clear();
        foreach (var pattern in services.Labels.Patterns())
            Patterns.Add(new PatternRowViewModel(pattern));
        OcrIgnoreText = string.Join(Environment.NewLine, services.Settings.OcrIgnore());
        _patternsSnapshot = PatternsSnapshot();
        _ocrIgnoreSnapshot = OcrIgnoreText;
        Refresh(SelectedEntry?.Id);
        // Re-read the entry every time the page is shown (a library-pack import may have changed descriptions).
        if (SelectedEntry is { } entry)
            Edit(entry);
        else if (!HasUnsavedChanges && Entries.FirstOrDefault() is { } first)
            SelectAndEdit(first);
        else if (!HasUnsavedChanges)
        {
            _entry = null;
            HasEntry = false;
        }
    }

    partial void OnSearchChanged(string value) => Refresh(SelectedEntry?.Id);

    /// <summary>The editor's fields; comparing against the snapshot avoids a per-property dirty flag.</summary>
    private string Snapshot() => string.Join('\u0001', Label, AliasesText, Kind?.Value, Description, LabelEn, Scope?.Value, Machine?.Value, Notes);

    private string PatternsSnapshot() => string.Join('\u0001', Patterns.Select(p =>
        string.Join('\u0002', p.Priority, p.Regex, p.Template, p.Kind.Value)));

    private bool HasEntryEdits => _entry is not null && Snapshot() != _snapshot;

    public bool HasUnsavedChanges => HasEntryEdits
        || PatternsSnapshot() != _patternsSnapshot
        || OcrIgnoreText != _ocrIgnoreSnapshot;

    public void DiscardPending()
    {
        var selectedId = _entry is { Id: > 0 } current ? current.Id
            : SelectedEntry is { Id: > 0 } selected ? selected.Id : (int?)null;

        Patterns.Clear();
        foreach (var pattern in services.Labels.Patterns())
            Patterns.Add(new PatternRowViewModel(pattern));
        SelectedPattern = null;
        OcrIgnoreText = string.Join(Environment.NewLine, services.Settings.OcrIgnore());
        _patternsSnapshot = PatternsSnapshot();
        _ocrIgnoreSnapshot = OcrIgnoreText;

        var saved = selectedId is int id ? services.Labels.List().FirstOrDefault(entry => entry.Id == id) : null;
        if (saved is not null)
        {
            if (!services.Labels.List(Search).Any(entry => entry.Id == saved.Id))
                Search = "";
            Refresh(saved.Id);
            SelectAndEdit(Entries.FirstOrDefault(entry => entry.Id == saved.Id) ?? saved);
            return;
        }

        _entry = null;
        Refresh(null);
        if (Entries.FirstOrDefault() is { } first)
            SelectAndEdit(first);
        else
        {
            SelectedEntry = null;
            HasEntry = false;
            Status = "";
        }
    }

    public async Task<bool> TrySavePendingAsync()
    {
        if (HasEntryEdits && !await SaveCoreAsync())
            return false;
        try
        {
            if (PatternsSnapshot() != _patternsSnapshot)
                SavePatterns();
            if (OcrIgnoreText != _ocrIgnoreSnapshot)
                SaveIgnore();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法保存", ex.Message);
            return false;
        }
    }

    /// <summary>Rebuilds the list without touching the editor, so typing in the search box never discards edits.</summary>
    private void Refresh(int? selectId)
    {
        Entries.Clear();
        foreach (var entry in services.Labels.List(Search))
            Entries.Add(entry);
        Count = $"{Entries.Count} 条";
        _suppressSelection = true;
        try
        {
            SelectedEntry = selectId is int id ? Entries.FirstOrDefault(e => e.Id == id) : null;
        }
        finally
        {
            _suppressSelection = false;
        }
        HasEntry = _entry is not null;
    }

    partial void OnSelectedEntryChanged(LabelEntry? value)
    {
        if (_suppressSelection || value is null)
            return;
        if (value.Id == _entry?.Id && value.Id != 0)
            return; // the list was refreshed; the editor already shows this entry
        if (!HasEntryEdits)
        {
            Edit(value);
            return;
        }
        _ = SwitchEntryAsync(value);
    }

    /// <summary>Picking another entry while this one has unsaved edits: 保存 / 不保存 / 取消.</summary>
    private async Task SwitchEntryAsync(LabelEntry target)
    {
        var decision = await services.Dialogs.AskSaveAsync("未保存的修改",
            $"「{_entry?.Label ?? "当前条目"}」有未保存的修改，切换到「{target.Label}」前要保存吗？");
        if (decision == SaveDecision.Cancel || (decision == SaveDecision.Save && !await SaveCoreAsync()))
        {
            RestoreSelection();
            return;
        }
        Edit(target);
    }

    private void RestoreSelection()
    {
        _suppressSelection = true;
        try
        {
            SelectedEntry = _entry is null ? null : Entries.FirstOrDefault(e => e.Id == _entry.Id);
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void SelectAndEdit(LabelEntry entry)
    {
        _suppressSelection = true;
        try
        {
            SelectedEntry = entry;
        }
        finally
        {
            _suppressSelection = false;
        }
        Edit(entry);
    }

    private void Edit(LabelEntry entry)
    {
        _entry = entry;
        Label = entry.Label;
        AliasesText = string.Join("、", entry.Aliases);
        Kind = Kinds.First(c => (ElementKind)c.Value == entry.Kind);
        HasAutomaticGroup = entry.Description.Contains(GroupToken, StringComparison.Ordinal);
        Description = FriendlyDescription(entry.Description);
        LabelEn = entry.LabelEn ?? "";
        Scope = Scopes.FirstOrDefault(c => (ModuleScope)c.Value == entry.Scope) ?? Scopes[0];
        Machine = MachineChoices.FirstOrDefault(c => (int)c.Value == entry.MachineId);
        Notes = entry.Notes ?? "";
        History.Clear();
        foreach (var item in entry.History.AsEnumerable().Reverse())
            History.Add(item with { Description = FriendlyDescription(item.Description) });
        HasEntry = true;
        _snapshot = Snapshot();
        Status = "";
    }

    private CancellationTokenSource? _auditCts;

    [RelayCommand]
    private void CancelAudit() => _auditCts?.Cancel();

    /// <summary>Has the model read the whole library for contradictions, inconsistent wording, typos and duplicates.</summary>
    [RelayCommand]
    private async Task Audit()
    {
        if (IsAuditing)
            return;
        if (services.Ai.Problem is { } problem)
        {
            AuditStatus = problem + "请在「设置」页填写大模型接口。";
            return;
        }
        using var cts = new CancellationTokenSource();
        _auditCts = cts;
        IsAuditing = true;
        AuditStatus = "AI 正在巡检释义库…";
        try
        {
            var findings = await services.Ai.AuditLabelsAsync(cts.Token);
            var entries = services.Labels.List().ToDictionary(e => e.Id);
            AuditFindings.Clear();
            foreach (var finding in findings)
                AuditFindings.Add(new LabelAuditRowViewModel(finding,
                    string.Join(" ", finding.Ids.Select(id => entries.TryGetValue(id, out var e) ? $"「{e.Label}」" : $"#{id}"))));
            AuditStatus = findings.Count == 0 ? "检查完成，没有发现问题。" : $"检查完成：{findings.Count} 条意见。双击或点「打开相关释义」去修改。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            AuditStatus = "已取消 AI 巡检。";
        }
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            AuditStatus = "巡检失败：" + AiErrors.Describe(ex);
        }
        finally
        {
            if (ReferenceEquals(_auditCts, cts)) _auditCts = null;
            IsAuditing = false;
        }
    }

    [RelayCommand]
    private void OpenFinding()
    {
        if (SelectedFinding is not { } finding)
            return;
        Search = "";
        SelectedEntry = Entries.FirstOrDefault(e => finding.Finding.Ids.Contains(e.Id));
        TabIndex = 0;
    }

    [RelayCommand]
    private async Task New()
    {
        if (!await PendingEdits.ResolveAsync(services.Dialogs, this, "新建条目前，要保存当前条目未保存的修改吗？"))
            return;
        SelectedEntry = null;
        Edit(new LabelEntry());
    }

    [RelayCommand]
    private async Task Save()
    {
        if (await SaveCoreAsync() && _entry is { } entry)
        {
            var scope = (ModuleScope)(Scope?.Value ?? ModuleScope.Builtin);
            Status = scope == ModuleScope.Machine && entry.MachineId is null
                ? "提示：选择「仅某机型」时请指定机型，否则不会被任何机型使用。"
                : "已保存。";
        }
    }

    [RelayCommand]
    private void DiscardEntry()
    {
        if (_entry is null)
            return;
        if (_entry.Id > 0)
        {
            Edit(_entry);
            RestoreSelection();
            return;
        }

        _entry = null;
        Refresh(null);
        if (Entries.FirstOrDefault() is { } first)
            SelectAndEdit(first);
        else
            HasEntry = false;
    }

    /// <summary>Writes the form; returns false when the library refused the change.</summary>
    private async Task<bool> SaveCoreAsync()
    {
        if (_entry is null)
            return false;
        var scope = (ModuleScope)(Scope?.Value ?? ModuleScope.Builtin);
        try
        {
            string storedDescription;
            try
            {
                storedDescription = _entry.Description.Contains(GroupToken, StringComparison.Ordinal)
                    ? AutomaticFieldText.Restore(_entry.Description, Description, GroupDisplayValues)
                    : Description;
            }
            catch (InvalidOperationException)
            {
                throw new InvalidOperationException("机构名称由画面自动填写，请只改周围说明。");
            }
            var saved = services.Labels.Save(new LabelEntry
            {
                Id = _entry.Id,
                Label = Label,
                Aliases = AliasesText.Split(['、', ',', '，', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                Kind = (ElementKind)(Kind?.Value ?? ElementKind.Button),
                Description = storedDescription,
                LabelEn = LabelEn,
                Scope = scope,
                MachineId = scope == ModuleScope.Machine ? Machine?.Value as int? : null,
                Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes,
            }, services.Author);
            Refresh(saved.Id);
            Edit(saved);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法保存", ex.Message);
            return false;
        }
    }

    private static string FriendlyDescription(string text) =>
        text.Replace(GroupToken, GroupDisplay, StringComparison.Ordinal);

    [RelayCommand]
    private async Task Delete()
    {
        if (_entry is not { Id: > 0 } entry)
            return;
        if (!await services.Dialogs.ConfirmAsync("删除条目", $"从释义库删除「{entry.Label}」？已写入手册的说明不受影响。", "删除"))
            return;
        services.Labels.Delete(entry.Id);
        _entry = null;
        HasEntry = false;
        Refresh(null);
        if (Entries.FirstOrDefault() is { } first)
            SelectAndEdit(first);
    }
    [RelayCommand]
    private void AddPattern()
    {
        var row = new PatternRowViewModel(new LabelPattern { Priority = 100, Regex = "^(.+?)啟動$", Template = "按此鍵可啟動{1}。" });
        Patterns.Add(row);
        SelectedPattern = row;
    }

    [RelayCommand]
    private void RemovePattern()
    {
        if (SelectedPattern is { } row)
            Patterns.Remove(row);
    }

    [RelayCommand]
    private void SavePatterns()
    {
        services.Labels.SavePatterns(Patterns.Select(p => p.ToPattern()));
        _patternsSnapshot = PatternsSnapshot();
        Status = "句式模板已保存。";
        RunTest();
    }

    /// <summary>Shows what the library and templates produce for a label, without saving anything.</summary>
    [RelayCommand]
    private void RunTest()
    {
        if (TestLabel.Trim().Length == 0)
        {
            TestResult = "";
            return;
        }
        var suggestion = services.Labels.Matcher().Suggest(TestLabel, TestGroup);
        TestResult = suggestion is null
            ? "没有匹配：需要手写，或新增释义条目／句式模板。"
            : $"{suggestion.SourceText}｜{Labels.Of(suggestion.Kind)}｜{suggestion.Description}";
    }

    [RelayCommand]
    private void SaveIgnore()
    {
        // '\r' must go: a Windows newline split leaves it on the last character, and the comparison is exact.
        services.Settings.SetOcrIgnore(OcrIgnoreText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        OcrIgnoreText = string.Join(Environment.NewLine, services.Settings.OcrIgnore());
        _ocrIgnoreSnapshot = OcrIgnoreText;
        Status = "OCR 忽略文字已保存。";
    }
}
