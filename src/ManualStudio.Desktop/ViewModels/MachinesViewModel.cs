using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using ManualStudio.Desktop.Services;
using ManualStudio.Import;

namespace ManualStudio.Desktop.ViewModels;

public sealed partial class VariableRowViewModel(string key, string value, string hint, Action<VariableRowViewModel>? remove = null)
    : ViewModelBase
{
    [ObservableProperty] public partial string Key { get; set; } = key;
    [ObservableProperty] public partial string Value { get; set; } = value;
    public string Hint { get; } = hint;

    /// <summary>Only company variables on the settings page can be removed; machine variables cannot.</summary>
    public bool CanRemove => remove is not null;

    [RelayCommand]
    private void Remove() => remove?.Invoke(this);
}

/// <summary>A reference document of the machine; changing the kind saves immediately.</summary>
public sealed partial class DocumentRowViewModel : ViewModelBase
{
    private readonly Action<DocumentRowViewModel>? _changed;

    public DocumentRowViewModel(MachineDocument document, Action<DocumentRowViewModel> changed)
    {
        Document = document;
        Kind = Labels.DocumentKinds.First(c => (DocumentKind)c.Value == document.Kind);
        _changed = changed;
    }

    public MachineDocument Document { get; }
    public IReadOnlyList<Choice> Kinds => Labels.DocumentKinds;
    public string FileName => Document.FileName;
    public string Summary => $"{Document.Text.Length:N0} 字 · {Document.CreatedAt:yyyy-MM-dd}";

    [ObservableProperty] public partial Choice? Kind { get; set; }

    partial void OnKindChanged(Choice? value)
    {
        if (value is { Value: DocumentKind kind } && kind != Document.Kind)
        {
            Document.Kind = kind;
            _changed?.Invoke(this);
        }
    }
}

/// <summary>One selectable machine capability; its name is stored unchanged in the existing Machine.Features list.</summary>
public sealed partial class FeatureOptionViewModel(string name, bool selected, Action<FeatureOptionViewModel> changed)
    : ViewModelBase
{
    public string Name { get; } = name;
    public string DisplayName => Name switch
    {
        "Robot" => "机器人",
        "讀碼" => "读码",
        "除靜電" => "除静电",
        "匯川伺服" => "汇川伺服",
        "台達伺服" => "台达伺服",
        _ => Name,
    };

    [ObservableProperty] public partial bool IsSelected { get; set; } = selected;

    partial void OnIsSelectedChanged(bool value) => changed(this);
}

/// <summary>Machine profiles: variables, features (drive module conditions), mechanisms and reference documents for AI.</summary>
public sealed partial class MachinesViewModel(AppServices services) : ViewModelBase, IActivatable, IUnsavedWork
{
    private static readonly Choice None = new("（无）", 0);

    /// <summary>Built-in machine variables always exist; only a custom row can be removed.</summary>
    private static readonly HashSet<string> BuiltinVariableKeys =
        VariableCatalog.OfSource(VariableSource.Machine).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);

    private Machine? _editing;
    private string _snapshot = "";
    private bool _suppressSelection;
    private bool _syncingFeatures;
    private IReadOnlyList<string> _knownFeatureNames = [];

    public ObservableCollection<Machine> Machines { get; } = [];
    public ObservableCollection<Choice> SeriesChoices { get; } = [];
    public ObservableCollection<Choice> BaseChoices { get; } = [];
    public ObservableCollection<VariableRowViewModel> Variables { get; } = [];
    public ObservableCollection<DocumentRowViewModel> Documents { get; } = [];
    public ObservableCollection<FeatureOptionViewModel> FeatureOptions { get; } = [];

    [ObservableProperty] public partial Machine? SelectedMachine { get; set; }
    [ObservableProperty] public partial bool HasEditor { get; set; }
    [ObservableProperty] public partial string Code { get; set; } = "";
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial Choice? SelectedSeries { get; set; }
    [ObservableProperty] public partial Choice? SelectedBase { get; set; }
    [ObservableProperty] public partial string FeaturesText { get; set; } = "";
    [ObservableProperty] public partial string MechanismsText { get; set; } = "";
    [ObservableProperty] public partial string KnownFeatures { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial bool HasDocuments { get; set; }
    [ObservableProperty] public partial bool IsReading { get; set; }
    [ObservableProperty] public partial string DocumentStatus { get; set; } = "";

    partial void OnFeaturesTextChanged(string value)
    {
        if (!_syncingFeatures)
            SyncFeatureOptions(ParseFeatures(value));
    }

    public void Activate() => Reload(SelectedMachine?.Id);

    /// <summary>Everything the editor writes back, so a plain "did anything change?" check needs no per-field tracking.</summary>
    private string Snapshot() => string.Join('\u0001',
        Code, Name, SelectedSeries?.Value, SelectedBase?.Value,
        string.Join('\u0004', SelectedFeatureNames()), MechanismsText,
        string.Join('\u0002', Variables.Select(v => v.Key + "\u0003" + v.Value)));

    public bool HasUnsavedChanges => _editing is not null && Snapshot() != _snapshot;

    public async Task<bool> TrySavePendingAsync() => await SaveCoreAsync();
    public void DiscardPending() => Reload(_editing?.Id);

    [RelayCommand]
    private async Task AddFeature()
    {
        if (await services.Dialogs.AskAsync("添加设备功能", "功能名称") is not { } form || string.IsNullOrWhiteSpace(form.Text)) return;
        SyncFeatureOptions(SelectedFeatureNames().Append(form.Text.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        _syncingFeatures = true;
        FeaturesText = string.Join(" ", SelectedFeatureNames());
        _syncingFeatures = false;
    }

    private void Reload(int? selectId)
    {
        Machines.Clear();
        foreach (var machine in services.Machines.List())
            Machines.Add(machine);
        SeriesChoices.Clear();
        SeriesChoices.Add(None);
        foreach (var series in services.Machines.ListSeries())
            SeriesChoices.Add(new Choice(series.Name, series.Id));
        _knownFeatureNames = services.Library.KnownFeatures();
        KnownFeatures = "已用过的功能选项：" + string.Join("、", _knownFeatureNames);
        _suppressSelection = true;
        try
        {
            SelectedMachine = Machines.FirstOrDefault(m => m.Id == selectId) ?? Machines.FirstOrDefault();
        }
        finally
        {
            _suppressSelection = false;
        }
        if (SelectedMachine is { } selected)
        {
            Edit(selected);
        }
        else
        {
            _editing = null;
            HasEditor = false;
            FeatureOptions.Clear();
        }
    }

    partial void OnSelectedMachineChanged(Machine? value)
    {
        if (_suppressSelection || value is null)
            return;
        if (value.Id == _editing?.Id && value.Id != 0)
            return; // the list was just refreshed; the editor already shows this machine
        if (!HasUnsavedChanges)
        {
            Edit(value);
            return;
        }
        _ = SwitchMachineAsync(value);
    }

    /// <summary>Picking another machine while this one has unsaved edits: 保存 / 不保存 / 取消.</summary>
    private async Task SwitchMachineAsync(Machine target)
    {
        var decision = await services.Dialogs.AskSaveAsync("未保存的修改",
            $"「{_editing?.Code ?? "当前机型"}」有未保存的修改，切换到「{target.Code}」前要保存吗？");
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
            SelectedMachine = _editing is null ? null : Machines.FirstOrDefault(m => m.Id == _editing.Id);
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void Edit(Machine machine)
    {
        _editing = machine;
        Code = machine.Code;
        Name = machine.Name;
        SelectedSeries = SeriesChoices.FirstOrDefault(c => (int)c.Value == (machine.SeriesId ?? 0)) ?? None;

        BaseChoices.Clear();
        BaseChoices.Add(None);
        foreach (var other in Machines.Where(m => m.Id != machine.Id || machine.Id == 0))
            BaseChoices.Add(new Choice($"{other.Code}  {other.Name}", other.Id));
        SelectedBase = BaseChoices.FirstOrDefault(c => (int)c.Value == (machine.BaseMachineId ?? 0)) ?? None;

        LoadFeatureOptions(machine.Features);
        MechanismsText = string.Join(Environment.NewLine, machine.Mechanisms);
        LoadVariables(machine);
        LoadDocuments(machine.Id);
        HasEditor = true;
        Status = "";
        DocumentStatus = "";
        _snapshot = Snapshot();
    }

    private void LoadFeatureOptions(IEnumerable<string> selectedFeatures)
    {
        var selected = selectedFeatures
            .Where(feature => !string.IsNullOrWhiteSpace(feature))
            .Select(feature => feature.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var names = selected.Concat(_knownFeatureNames).Distinct(StringComparer.OrdinalIgnoreCase);

        _syncingFeatures = true;
        try
        {
            FeatureOptions.Clear();
            foreach (var name in names)
                FeatureOptions.Add(new FeatureOptionViewModel(name,
                    selected.Contains(name, StringComparer.OrdinalIgnoreCase), FeatureSelectionChanged));
            FeaturesText = string.Join(" ", selected);
        }
        finally
        {
            _syncingFeatures = false;
        }
    }

    private void SyncFeatureOptions(IReadOnlyList<string> selected)
    {
        _syncingFeatures = true;
        try
        {
            foreach (var name in selected)
                if (!FeatureOptions.Any(option => option.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    FeatureOptions.Add(new FeatureOptionViewModel(name, selected: true, changed: FeatureSelectionChanged));

            foreach (var option in FeatureOptions)
                option.IsSelected = selected.Contains(option.Name, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _syncingFeatures = false;
        }
    }

    private void FeatureSelectionChanged(FeatureOptionViewModel _)
    {
        if (_syncingFeatures)
            return;
        _syncingFeatures = true;
        try
        {
            FeaturesText = string.Join(" ", FeatureOptions.Where(item => item.IsSelected).Select(item => item.Name));
        }
        finally
        {
            _syncingFeatures = false;
        }
    }

    private static IReadOnlyList<string> ParseFeatures(string text) =>
        text.Split([' ', ',', '，', '、', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(feature => feature.Trim())
            .Where(feature => feature.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private IReadOnlyList<string> SelectedFeatureNames() =>
        FeatureOptions.Where(option => option.IsSelected).Select(option => option.Name).ToList();

    private void LoadDocuments(int machineId)
    {
        Documents.Clear();
        if (machineId > 0)
            foreach (var document in services.Ai.Documents(machineId))
                Documents.Add(new DocumentRowViewModel(document, row => services.Ai.SaveDocument(row.Document)));
        HasDocuments = Documents.Count > 0;
    }

    private static readonly string[] DocumentPatterns =
        [.. DocumentText.TextExtensions.Concat(DocumentText.ImageExtensions).Select(e => "*" + e)];

    /// <summary>Reads files as plain text (pictures through OCR) and stores them with the machine.</summary>
    [RelayCommand]
    private async Task AddDocuments()
    {
        if (_editing is not { Id: > 0 } machine)
        {
            Status = "请先保存机型，再添加参考资料。";
            return;
        }
        var paths = await services.Dialogs.PickFilesAsync("添加参考资料", "规格书、报警列表、PLC 注释、时序图", DocumentPatterns);
        if (paths.Count == 0 || IsReading)
            return;
        using var cts = new CancellationTokenSource();
        _readCts = cts;
        IsReading = true;
        var failures = new List<string>();
        var added = 0;
        var cancelled = false;
        try
        {
            foreach (var path in paths)
            {
                cts.Token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                DocumentStatus = $"正在读取 {name}…";
                try
                {
                    var text = DocumentText.IsImage(path)
                        ? DocumentText.FromOcr(await services.Ocr.RecognizeAsync(path, cts.Token))
                        : await Task.Run(() =>
                        {
                            cts.Token.ThrowIfCancellationRequested();
                            return DocumentText.Extract(path);
                        }, cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                    services.Ai.AddDocument(machine.Id, name, text);
                    added++;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or UnauthorizedAccessException or FormatException)
                {
                    UiLog.Failure(ex);
                    failures.Add($"{name}：{ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            cancelled = true;
        }
        finally
        {
            if (ReferenceEquals(_readCts, cts)) _readCts = null;
            IsReading = false;
        }
        // The user may have switched machines while the files were being read; never replace another machine's list.
        if (_editing?.Id == machine.Id)
        {
            LoadDocuments(machine.Id);
            DocumentStatus = cancelled
                ? $"已取消读取（已添加 {added} 份资料）。"
                : $"已添加 {added} 份资料，请检查类型是否正确。";
            if (failures.Count > 0)
                await services.Dialogs.ShowMessageAsync("部分文件无法读取", string.Join(Environment.NewLine, failures));
        }
    }

    private CancellationTokenSource? _readCts;

    [RelayCommand]
    private void CancelRead() => _readCts?.Cancel();

    [RelayCommand]
    private async Task PasteDocument()
    {
        if (_editing is not { Id: > 0 } machine)
        {
            Status = "请先保存机型，再添加参考资料。";
            return;
        }
        if (await services.Dialogs.AskAsync("粘贴资料", "资料名称", "", "类型", Labels.DocumentKinds) is not { } form)
            return;
        var text = await services.Dialogs.EditTextAsync(form.Text, "粘贴资料文字（例如从 PLC 软件复制的注释表、规格书段落）。", "");
        if (string.IsNullOrWhiteSpace(text))
            return;
        services.Ai.AddDocument(machine.Id, form.Text, text, (DocumentKind?)form.Choice);
        LoadDocuments(machine.Id);
    }

    [RelayCommand]
    private async Task OpenDocument(DocumentRowViewModel row)
    {
        var text = await services.Dialogs.EditTextAsync(row.FileName,
            "AI 只看到这里的文字。可删除无关内容、修正 OCR 错字；资料过长时会提示精简或拆分。", row.Document.Text);
        if (text is null || text == row.Document.Text)
            return;
        row.Document.Text = text;
        services.Ai.SaveDocument(row.Document);
        LoadDocuments(row.Document.MachineId);
    }

    [RelayCommand]
    private async Task DeleteDocument(DocumentRowViewModel row)
    {
        if (!await services.Dialogs.ConfirmAsync("删除资料", $"删除参考资料「{row.FileName}」？", "删除"))
            return;
        services.Ai.DeleteDocument(row.Document.Id);
        LoadDocuments(row.Document.MachineId);
    }

    private void LoadVariables(Machine machine)
    {
        MachineLineage? baseLineage = machine.BaseMachineId is int baseId ? services.Machines.Lineage(baseId) : null;
        Variables.Clear();
        var keys = VariableCatalog.OfSource(VariableSource.Machine).Select(v => v.Key)
            .Concat(machine.Variables.Keys)
            .Distinct();
        foreach (var key in keys)
        {
            var definition = VariableCatalog.All.FirstOrDefault(v => v.Key == key);
            var inherited = baseLineage?.Variable(key);
            var hint = inherited is not null ? $"未填则继承：{inherited}" : definition?.Description ?? "";
            var remove = BuiltinVariableKeys.Contains(key)
                ? null
                : new Action<VariableRowViewModel>(row => Variables.Remove(row));
            Variables.Add(new VariableRowViewModel(key, machine.Variables.GetValueOrDefault(key, ""), hint, remove));
        }
    }

    [RelayCommand]
    private async Task New()
    {
        if (!await PendingEdits.ResolveAsync(services.Dialogs, this, "新建机型前，要保存当前机型未保存的修改吗？"))
            return;
        _editing = null;
        SelectedMachine = null;
        Edit(new Machine { Code = "", Name = "" });
    }

    [RelayCommand]
    private async Task Derive()
    {
        if (SelectedMachine is not { Id: > 0 } source)
            return;
        if (await services.Dialogs.AskAsync("基于此机型新建", $"新机型代码（沿用 {source.Code} 的通用资料）") is not { } form)
            return;
        if (!await PendingEdits.ResolveAsync(services.Dialogs, this, "新建机型前，要保存当前机型未保存的修改吗？"))
            return;
        try
        {
            var machine = services.Machines.Derive(source.Id, form.Text, source.Name);
            Reload(machine.Id);
            Status = $"已建立 {machine.Code}，请修改名称、设备参数及适用功能。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法新建机型", ex.Message);
        }
    }

    [RelayCommand]
    private void AddVariable()
    {
        VariableRowViewModel? row = null;
        row = new VariableRowViewModel("", "", "填写参数名称和内容", r => Variables.Remove(r));
        Variables.Add(row);
    }

    [RelayCommand]
    private async Task AddSeries()
    {
        if (await services.Dialogs.AskAsync("新增产品系列", "系列名称") is not { } form)
            return;
        try
        {
            var series = services.Machines.AddSeries(form.Text);
            var choice = new Choice(series.Name, series.Id);
            if (SeriesChoices.All(c => (int)c.Value != series.Id))
                SeriesChoices.Add(choice);
            SelectedSeries = SeriesChoices.First(c => (int)c.Value == series.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法新增系列", ex.Message);
        }
    }

    [RelayCommand]
    private async Task Save()
    {
        if (await SaveCoreAsync())
            Status = "已保存。";
    }

    /// <summary>Writes the editor; returns false when validation or the database refused the change.</summary>
    private async Task<bool> SaveCoreAsync()
    {
        if (_editing is null)
            return false;
        var rows = Variables.Select(v => (Key: v.Key.Trim(), Value: v.Value.Trim())).ToList();
        var orphan = rows.Where(r => r.Key.Length == 0 && r.Value.Length > 0).Select(r => r.Value).FirstOrDefault();
        if (orphan is not null)
        {
            await services.Dialogs.ShowMessageAsync("设备参数缺少名称",
                $"有一行设备参数只填了内容「{orphan}」，但没有名称；请补上名称或删除这一行。");
            return false;
        }
        var duplicate = rows.Where(r => r.Key.Length > 0).GroupBy(r => r.Key).FirstOrDefault(g => g.Count() > 1)?.Key;
        if (duplicate is not null)
        {
            await services.Dialogs.ShowMessageAsync("设备参数名称重复",
                $"设备参数「{duplicate}」重复了；请合并成一行后再保存。");
            return false;
        }
        var machine = new Machine
        {
            Id = _editing.Id,
            Code = Code,
            Name = Name,
            SeriesId = SelectedSeries is { Value: int seriesId and > 0 } ? seriesId : null,
            BaseMachineId = SelectedBase is { Value: int baseId and > 0 } ? baseId : null,
            Variables = rows.Where(r => r.Key.Length > 0).ToDictionary(r => r.Key, r => r.Value),
            Features = SelectedFeatureNames().ToList(),
            Mechanisms = MechanismsText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList(),
        };
        try
        {
            var saved = services.Machines.Save(machine);
            Reload(saved.Id);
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
        if (SelectedMachine is not { Id: > 0 } machine)
            return;
        if (!await services.Dialogs.ConfirmAsync("删除机型", $"删除机型「{machine.Code}」及其专属模块？", "删除"))
            return;
        if (services.Machines.Delete(machine.Id) is { } reason)
            await services.Dialogs.ShowMessageAsync("无法删除", reason);
        else
            Reload(null);
    }
}
