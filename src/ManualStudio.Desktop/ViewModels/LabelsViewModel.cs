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
    [ObservableProperty] public partial bool IsProjected { get; set; }
    [ObservableProperty] public partial string Label { get; set; } = "";
    [ObservableProperty] public partial string AliasesText { get; set; } = "";
    [ObservableProperty] public partial Choice? Kind { get; set; }
    [ObservableProperty] public partial string Description { get; set; } = "";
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
    [ObservableProperty] public partial int TabIndex { get; set; }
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

    private void Edit(LabelEntry entry)
    {
        _entry = entry;
        IsProjected = LabelService.IsProjected(entry);
        Label = entry.Label;
        AliasesText = string.Join("、", entry.Aliases);
        Kind = Kinds.First(c => (ElementKind)c.Value == entry.Kind);
        Description = entry.Description;
        LabelEn = entry.LabelEn ?? "";
        Scope = Scopes.FirstOrDefault(c => (ModuleScope)c.Value == entry.Scope) ?? Scopes[0];
        Machine = MachineChoices.FirstOrDefault(c => (int)c.Value == entry.MachineId);
        Notes = entry.Notes ?? "";
        History.Clear();
        foreach (var item in entry.History.AsEnumerable().Reverse())
            History.Add(item);
        HasEntry = true;
        _snapshot = Snapshot();
        Status = "";
    }

    /// <summary>Has the model read the whole library for contradictions, inconsistent wording, typos and duplicates.</summary>
    [RelayCommand]
    private async Task Audit()
    {
        if (services.Ai.Problem is { } problem)
        {
            AuditStatus = problem + "请在「设置」页填写大模型接口。";
            return;
        }
        IsAuditing = true;
        AuditStatus = "AI 正在巡检释义库…";
        try
        {
            var findings = await services.Ai.AuditLabelsAsync();
            var entries = services.Labels.List().ToDictionary(e => e.Id);
            AuditFindings.Clear();
            foreach (var finding in findings)
                AuditFindings.Add(new LabelAuditRowViewModel(finding,
                    string.Join(" ", finding.Ids.Select(id => entries.TryGetValue(id, out var e) ? $"「{e.Label}」" : $"#{id}"))));
            AuditStatus = findings.Count == 0 ? "巡检完成，没有发现问题。" : $"巡检完成：{findings.Count} 条意见。双击或点「打开条目」去修改。";
        }
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            AuditStatus = "巡检失败：" + AiErrors.Describe(ex);
        }
        finally
        {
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

    /// <summary>Writes the form; returns false when the library refused the change.</summary>
    private async Task<bool> SaveCoreAsync()
    {
        if (_entry is null)
            return false;
        if (IsProjected)
        {
            Status = "该条目来自历史已发布知识版本，目前只读；需要调整本手册的说明时，请在模块库或手册工作台中编辑对应元件。";
            return false;
        }
        var scope = (ModuleScope)(Scope?.Value ?? ModuleScope.Builtin);
        try
        {
            var saved = services.Labels.Save(new LabelEntry
            {
                Id = _entry.Id,
                Label = Label,
                Aliases = AliasesText.Split(['、', ',', '，', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                Kind = (ElementKind)(Kind?.Value ?? ElementKind.Button),
                Description = Description,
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

    [RelayCommand]
    private async Task Delete()
    {
        if (_entry is not { Id: > 0 } entry)
            return;
        if (IsProjected)
        {
            Status = "该条目由知识发布维护，不能在旧释义库中删除。";
            return;
        }
        if (!await services.Dialogs.ConfirmAsync("删除条目", $"从释义库删除「{entry.Label}」？已写入手册的说明不受影响。", "删除"))
            return;
        services.Labels.Delete(entry.Id);
        _entry = null;
        HasEntry = false;
        Refresh(null);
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
