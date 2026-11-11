using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using ManualStudio.Assembly;
using ManualStudio.Data.Services;
using ManualStudio.Data.Seed;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>Library maintenance: edit any module in place (new version), browse history, roll back.</summary>
public sealed partial class LibraryViewModel(AppServices services, Action<int>? editMachine = null) : ViewModelBase, IActivatable, IUnsavedWork
{
    private Module? _module;
    private Dictionary<int, string> _machineCodes = [];
    private Dictionary<int, ManualChapter> _chapterByModule = [];
    private HashSet<int> _explicitChapterModules = [];
    private HashSet<int> _reusableModuleIds = [];
    private ManualChapter _loadedChapter;
    private Choice _activeChapterFilter = Chapters[0];
    private string _snapshot = "";
    private bool _suppressSelection;
    private bool _suppressChapterSelection;
    private bool _suppressChapterFilter;
    private int _chapterSwitchVersion;
    private int _previewSwitchVersion;
    private bool _suppressPreviewSelection;
    private Dictionary<int, Machine> _machines = [];
    private IReadOnlyDictionary<string, string> _previewValues = new Dictionary<string, string>();
    private IReadOnlyList<string>? _previewFeatures;

    private static readonly IReadOnlyList<Choice> Chapters =
    [
        new("第1章 安全与预防", ManualChapter.Safety),
        new("第2章 动作概述", ManualChapter.Action),
        new("第3章 人机接口操作说明", ManualChapter.Hmi),
        new("第4章 故障讯息及排除方法", ManualChapter.Fault),
        new("第5章 维护与保养", ManualChapter.Maintenance),
        new("第6章 耗材与清单", ManualChapter.Parts),
        new("未归类", ManualChapter.Unclassified),
    ];

    public IReadOnlyList<Choice> TypeFilters => Labels.AllModuleTypes;
    public IReadOnlyList<Choice> ScopeFilters => Labels.AllScopes;
    public IReadOnlyList<Choice> ScopeChoices { get; } =
    [new("全部机型", ModuleScope.Builtin), new("指定系列", ModuleScope.Series), new("指定机型", ModuleScope.Machine)];
    public IReadOnlyList<Choice> ChapterFilters => Chapters;
    public IReadOnlyList<Choice> ChapterChoices => Chapters;
    public ObservableCollection<LibraryItemViewModel> Items { get; } = [];
    public ObservableCollection<ModuleRevision> Revisions { get; } = [];
    public ObservableCollection<Choice> SeriesChoices { get; } = [];
    public ObservableCollection<Choice> MachineChoices { get; } = [];

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial Choice TypeFilter { get; set; } = Labels.AllModuleTypes[0];
    [ObservableProperty] public partial Choice ScopeFilter { get; set; } = Labels.AllScopes[0];
    [ObservableProperty] public partial Choice ChapterFilter { get; set; } = Chapters[0];
    [ObservableProperty] public partial LibraryItemViewModel? SelectedItem { get; set; }
    [ObservableProperty] public partial ModuleEditorViewModel? Editor { get; set; }
    [ObservableProperty] public partial IReadOnlyList<Block> PreviewBlocks { get; set; } = [];
    [ObservableProperty] public partial bool IsEditingContent { get; set; }
    [ObservableProperty] public partial Choice? ModuleChapter { get; set; }
    [ObservableProperty] public partial string ChapterLabel { get; set; } = "";
    [ObservableProperty] public partial string ChapterSourceText { get; set; } = "";
    [ObservableProperty] public partial string ScopeSummary { get; set; } = "";
    [ObservableProperty] public partial string Key { get; set; } = "";
    [ObservableProperty] public partial int SortOrder { get; set; }
    [ObservableProperty] public partial string Notes { get; set; } = "";
    [ObservableProperty] public partial Choice? Scope { get; set; }
    [ObservableProperty] public partial Choice? Series { get; set; }
    [ObservableProperty] public partial Choice? MachineChoice { get; set; }
    [ObservableProperty] public partial ModuleRevision? SelectedRevision { get; set; }
    [ObservableProperty] public partial string UsageText { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial Choice? PreviewMachine { get; set; }
    [ObservableProperty] public partial string PreviewTitle { get; set; } = "";
    [ObservableProperty] public partial string PreviewStatus { get; set; } = "";
    public bool UsesSeries => Scope?.Value is ModuleScope.Series;
    public bool UsesMachine => Scope?.Value is ModuleScope.Machine;
    public bool IsParameterContent => _module?.Type == ModuleType.Spec;
    public bool CanEditContent => _module is not null && !IsParameterContent;

    public bool IsClassificationDirty => _module is not null
        && ModuleChapter?.Value is ManualChapter chapter
        && chapter != _loadedChapter;

    public bool IsPreviewing => Editor is not null && !IsEditingContent;
    public bool HasSelection => Editor is not null;
    public bool HasNoSelection => Editor is null;
    public bool HasMetadataChanges => _module is not null && (Snapshot() != _snapshot
        || Editor?.ConditionText != (_module.Condition?.ToString() ?? ""));

    /// <summary>Set while a shared section is edited on behalf of a manual; saving or cancelling goes back there.</summary>
    private Action? _returnTo;
    public bool CanReturn => _returnTo is not null;

    /// <summary>
    /// Opens one module for editing on behalf of a manual: its chapter, the manual's machine as preview, the editor open.
    /// Returns false when the module is not in this list (per-manual content) or the page holds unsaved edits.
    /// </summary>
    public bool OpenForEditing(int moduleId, int machineId, Action returnTo)
    {
        Activate();
        if (HasUnsavedChanges)
            return false;
        if (_chapterByModule.TryGetValue(moduleId, out var chapter)
            && Chapters.FirstOrDefault(c => (ManualChapter)c.Value == chapter) is { } chapterChoice)
        {
            RestoreChapterFilter(chapterChoice);
            _activeChapterFilter = chapterChoice;
        }
        _suppressPreviewSelection = true;
        PreviewMachine = MachineChoices.FirstOrDefault(c => (int)c.Value == machineId) ?? PreviewMachine;
        _suppressPreviewSelection = false;
        Search = "";
        Refresh(moduleId);
        if (Items.FirstOrDefault(i => i.Module.Id == moduleId) is not { } item)
            return false;
        SelectAndLoad(item);
        IsEditingContent = CanEditContent;
        _returnTo = returnTo;
        OnPropertyChanged(nameof(CanReturn));
        Status = "正在修改共用内容，保存后所有使用它的手册都会更新。";
        return true;
    }

    private void ReturnIfRequested()
    {
        var back = _returnTo;
        _returnTo = null;
        OnPropertyChanged(nameof(CanReturn));
        back?.Invoke();
    }

    [RelayCommand]
    private async Task ReturnToManual()
    {
        if (await PendingEdits.ResolveAsync(services.Dialogs, this, "返回手册前，要保存当前修改吗？"))
            ReturnIfRequested();
    }

    public void Activate()
    {
        if (_returnTo is not null)
        {
            _returnTo = null;
            OnPropertyChanged(nameof(CanReturn));
        }
        var hadUnsavedChanges = HasUnsavedChanges;
        var selectedId = SelectedItem?.Module.Id ?? _module?.Id;
        var machines = services.Machines.List();
        _machines = machines.ToDictionary(machine => machine.Id);
        _machineCodes = machines.ToDictionary(m => m.Id, m => m.Code);
        SeriesChoices.Clear();
        foreach (var series in services.Machines.ListSeries())
            SeriesChoices.Add(new Choice(series.Name, series.Id));
        var previewId = PreviewMachine?.Value as int?;
        _suppressPreviewSelection = true;
        MachineChoices.Clear();
        foreach (var machine in machines)
            MachineChoices.Add(new Choice($"{machine.Code}  {machine.Name}", machine.Id));
        PreviewMachine = MachineChoices.FirstOrDefault(choice => (int)choice.Value == previewId) ?? MachineChoices.FirstOrDefault();
        _suppressPreviewSelection = false;
        Refresh(selectedId);
        // Re-read the record every time the page is shown: a library import on another page may have changed it.
        if (!hadUnsavedChanges && SelectedItem is { } item)
            Load(item.Module.Id);
        else if (!hadUnsavedChanges && Items.FirstOrDefault() is { } first)
        {
            SelectAndLoad(first);
        }
        else if (!hadUnsavedChanges)
        {
            ClearSelection();
        }
    }

    partial void OnSearchChanged(string value) => Refresh(SelectedItem?.Module.Id);
    partial void OnTypeFilterChanged(Choice value) => Refresh(SelectedItem?.Module.Id);
    partial void OnScopeFilterChanged(Choice value) => Refresh(SelectedItem?.Module.Id);
    partial void OnChapterFilterChanged(Choice oldValue, Choice newValue)
    {
        if (!_suppressChapterFilter)
            _ = SwitchChapterAsync(oldValue, newValue, ++_chapterSwitchVersion);
    }
    partial void OnIsEditingContentChanged(bool value) => OnPropertyChanged(nameof(IsPreviewing));
    partial void OnEditorChanged(ModuleEditorViewModel? oldValue, ModuleEditorViewModel? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= EditorPropertyChanged;
        if (newValue is not null) newValue.PropertyChanged += EditorPropertyChanged;
        OnPropertyChanged(nameof(IsPreviewing));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasNoSelection));
        OnPropertyChanged(nameof(HasMetadataChanges));
    }

    private void EditorPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModuleEditorViewModel.ConditionText))
            OnPropertyChanged(nameof(HasMetadataChanges));
    }

    partial void OnModuleChapterChanged(Choice? value)
    {
        if (!_suppressChapterSelection)
            OnPropertyChanged(nameof(IsClassificationDirty));
    }

    partial void OnKeyChanged(string value) => OnPropertyChanged(nameof(HasMetadataChanges));
    partial void OnSortOrderChanged(int value) => OnPropertyChanged(nameof(HasMetadataChanges));
    partial void OnNotesChanged(string value) => OnPropertyChanged(nameof(HasMetadataChanges));

    partial void OnScopeChanged(Choice? value)
    {
        RefreshScopeSummary();
        OnPropertyChanged(nameof(UsesSeries));
        OnPropertyChanged(nameof(UsesMachine));
        OnPropertyChanged(nameof(HasMetadataChanges));
    }

    partial void OnSeriesChanged(Choice? value)
    {
        RefreshScopeSummary();
        OnPropertyChanged(nameof(HasMetadataChanges));
    }

    partial void OnMachineChoiceChanged(Choice? value)
    {
        RefreshScopeSummary();
        OnPropertyChanged(nameof(HasMetadataChanges));
    }

    /// <summary>The editor's content plus the metadata fields on the form; both are lost if the page is left without saving.</summary>
    private string Snapshot() => string.Join('\u0001', Key, SortOrder, Notes, Scope?.Value, Series?.Value, MachineChoice?.Value);

    public bool HasUnsavedChanges => Editor?.IsDirty == true
        || (_module is not null && Snapshot() != _snapshot)
        || IsClassificationDirty;

    public async Task<bool> TrySavePendingAsync() => await SaveAllPendingAsync();
    public void DiscardPending()
    {
        if (_module is not null) Load(_module.Id);
    }

    partial void OnPreviewMachineChanged(Choice? oldValue, Choice? newValue)
    {
        if (!_suppressPreviewSelection && _module is not null)
            _ = SwitchPreviewAsync(oldValue, newValue, ++_previewSwitchVersion);
    }

    private async Task SwitchPreviewAsync(Choice? previous, Choice? next, int version)
    {
        if (HasUnsavedChanges)
        {
            var decision = await services.Dialogs.AskSaveAsync("未保存的内容", "切换预览机型前，要保存当前修改吗？");
            if (version != _previewSwitchVersion) return;
            if (decision == SaveDecision.Cancel || decision == SaveDecision.Save && !await SaveAllPendingAsync())
            {
                _suppressPreviewSelection = true;
                PreviewMachine = previous;
                _suppressPreviewSelection = false;
                return;
            }
        }
        if (version == _previewSwitchVersion && Equals(PreviewMachine, next) && _module is not null)
        {
            Refresh(_module.Id);
            Load(_module.Id);
        }
    }

    /// <summary>Rebuilds the list. The editor is left alone, so typing in the search box never discards edits.</summary>
    private void Refresh(int? selectId)
    {
        var catalog = services.ChapterCatalog.List();
        _chapterByModule = catalog.ToDictionary(entry => entry.Module.Id, entry => entry.Chapter);
        _explicitChapterModules = catalog.Where(entry => entry.IsExplicit).Select(entry => entry.Module.Id).ToHashSet();
        _reusableModuleIds = catalog.Where(entry => entry.IsReusable).Select(entry => entry.Module.Id).ToHashSet();
        var query = new ModuleQuery(Search, TypeFilter.Value as ModuleType?, ScopeFilter.Value as ModuleScope?);
        var globals = services.Settings.GlobalVariables();
        Items.Clear();
        foreach (var module in services.Library.List(query))
        {
            if (!_reusableModuleIds.Contains(module.Id))
                continue;
            var chapter = _chapterByModule.GetValueOrDefault(module.Id, ManualChapter.Unclassified);
            if (ChapterFilter.Value is ManualChapter filterChapter && chapter != filterChapter)
                continue;
            var owner = module.Scope switch
            {
                ModuleScope.Machine => _machineCodes.GetValueOrDefault(module.MachineId ?? 0, "机型") + (module.BaseModuleId is null ? "" : " 覆盖"),
                ModuleScope.Builtin => "通用",
                _ => "系列共用",
            };
            var machineId = module.Scope == ModuleScope.Machine ? module.MachineId : PreviewMachine?.Value as int?;
            var machine = machineId is int id ? _machines.GetValueOrDefault(id) : _machines.Values.FirstOrDefault();
            var values = machine is null ? new Dictionary<string, string>() : ManualRenderer.BuildVariables(
                new Manual { MachineId = machine.Id, Title = ManualTitles.Default(machine) },
                MachineLineage.Build(machine, id => _machines.GetValueOrDefault(id)), new RenderOptions { GlobalVariables = globals });
            var title = InlineText.Resolve(module.Title, key => values.GetValueOrDefault(key, "尚未填写"));
            Items.Add(new LibraryItemViewModel(module, owner, title));
        }
        _suppressSelection = true;
        try
        {
            SelectedItem = selectId is int id ? Items.FirstOrDefault(i => i.Module.Id == id) : null;
        }
        finally
        {
            _suppressSelection = false;
        }
        if (_module is null)
        {
            Editor = null;
            PreviewBlocks = [];
        }
    }

    private async Task SwitchChapterAsync(Choice oldValue, Choice newValue, int version)
    {
        if (HasUnsavedChanges)
        {
            var decision = await services.Dialogs.AskSaveAsync("未保存的章节内容", "切换章节前，要保存当前修改吗？");
            if (version != _chapterSwitchVersion)
                return;
            if (decision == SaveDecision.Cancel || decision == SaveDecision.Save && !await SaveAllPendingAsync())
            {
                RestoreChapterFilter(_activeChapterFilter);
                return;
            }
        }
        if (version != _chapterSwitchVersion || !Equals(ChapterFilter, newValue))
            return;
        _activeChapterFilter = newValue;
        Refresh(null);
        if (Items.FirstOrDefault() is { } first)
            SelectAndLoad(first);
        else
            ClearSelection();
    }

    private void RestoreChapterFilter(Choice value)
    {
        _suppressChapterFilter = true;
        try
        {
            ChapterFilter = value;
        }
        finally
        {
            _suppressChapterFilter = false;
        }
    }

    private void SelectAndLoad(LibraryItemViewModel item)
    {
        _suppressSelection = true;
        try
        {
            SelectedItem = item;
        }
        finally
        {
            _suppressSelection = false;
        }
        Load(item.Module.Id);
    }

    private void ClearSelection()
    {
        _suppressSelection = true;
        try
        {
            SelectedItem = null;
        }
        finally
        {
            _suppressSelection = false;
        }
        _module = null;
        Editor = null;
        PreviewBlocks = [];
        PreviewTitle = "";
        PreviewStatus = "";
        Revisions.Clear();
        UsageText = "";
        ChapterLabel = "";
        ChapterSourceText = "";
        ScopeSummary = "";
        Status = "";
    }

    partial void OnSelectedItemChanged(LibraryItemViewModel? value)
    {
        if (_suppressSelection || value is null)
            return;
        if (value.Module.Id == _module?.Id)
            return; // the list was refreshed (search/filter/save); the editor already shows this module
        if (!HasUnsavedChanges)
        {
            Load(value.Module.Id);
            return;
        }
        _ = SwitchModuleAsync(value);
    }

    /// <summary>Picking another module while the current one has unsaved edits: 保存 / 不保存 / 取消.</summary>
    private async Task SwitchModuleAsync(LibraryItemViewModel target)
    {
        var decision = await services.Dialogs.AskSaveAsync("未保存的修改",
            $"「{_module?.Title ?? "当前模块"}」有未保存的修改，切换到「{target.Module.Title}」前要保存吗？");
        if (decision == SaveDecision.Cancel || (decision == SaveDecision.Save && !await SaveAllPendingAsync()))
        {
            RestoreSelection();
            return;
        }
        if (Items.FirstOrDefault(item => item.Module.Id == target.Module.Id) is { } currentTarget)
            SelectAndLoad(currentTarget);
        else
            ClearSelection();
    }

    private void RestoreSelection()
    {
        _suppressSelection = true;
        try
        {
            SelectedItem = _module is null ? null : Items.FirstOrDefault(i => i.Module.Id == _module.Id);
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    private void Load(int moduleId)
    {
        _module = services.Library.Get(moduleId);
        if (_module is null)
        {
            Editor = null;
            PreviewBlocks = [];
            return;
        }
        Key = _module.Key;
        SortOrder = _module.SortOrder;
        Notes = _module.Notes ?? "";
        Scope = ScopeChoices.First(c => (ModuleScope)c.Value == _module.Scope);
        Series = SeriesChoices.FirstOrDefault(c => (int)c.Value == _module.SeriesId);
        MachineChoice = MachineChoices.FirstOrDefault(c => (int)c.Value == _module.MachineId);
        _loadedChapter = _chapterByModule.GetValueOrDefault(_module.Id, ManualChapter.Unclassified);
        SetModuleChapter(_loadedChapter);
        RefreshChapterSummary();
        RefreshScopeSummary();
        var usage = services.Library.UsageCount(moduleId);
        UsageText = usage == 0 ? "目前没有手册使用。" : $"有 {usage} 处手册使用此模块。";
        var info = $"直接编辑模块库：保存后版本号 +1（目前 v{_module.Version}），引用它的手册会收到更新提示。";
        UpdatePreview(_module);
        Editor = CreateEditor(_module, info);
        IsEditingContent = false;
        Revisions.Clear();
        foreach (var revision in services.Library.Revisions(moduleId))
            Revisions.Add(revision);
        _snapshot = Snapshot();
        OnPropertyChanged(nameof(HasMetadataChanges));
        Status = "";
        OnPropertyChanged(nameof(IsParameterContent));
        OnPropertyChanged(nameof(CanEditContent));
    }

    private void UpdatePreview(Module module)
    {
        var selectedId = PreviewMachine?.Value as int?;
        if (module.Scope == ModuleScope.Machine && module.MachineId is int owner && _machines.ContainsKey(owner)) selectedId = owner;
        var machine = selectedId is int id ? _machines.GetValueOrDefault(id) : _machines.Values.FirstOrDefault();
        if (machine is null)
        {
            _previewValues = new Dictionary<string, string>();
            _previewFeatures = null;
            PreviewBlocks = [];
            PreviewTitle = module.Title;
            PreviewStatus = "请先添加机型资料。";
            return;
        }
        _suppressPreviewSelection = true;
        PreviewMachine = MachineChoices.FirstOrDefault(choice => (int)choice.Value == machine.Id);
        _suppressPreviewSelection = false;
        var lineage = services.Machines.Lineage(machine.Id);
        _previewFeatures = lineage.Features;
        var manual = new Manual { MachineId = machine.Id, Title = ManualTitles.Default(machine) };
        var values = ManualRenderer.BuildVariables(manual, lineage, new RenderOptions { GlobalVariables = services.Settings.GlobalVariables() });
        var missing = new HashSet<string>();
        foreach (var key in module.Blocks.SelectMany(block => block.Texts()).Append(module.Title).SelectMany(InlineText.FindVariables))
            if (!values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            {
                missing.Add(key);
                values[key] = "尚未填写";
            }
        _previewValues = values;
        string Show(string text) => InlineText.Resolve(text, key => values.GetValueOrDefault(key));
        PreviewTitle = Show(module.Title);
        PreviewBlocks = module.CloneBlocks().Where(block => Condition.Allows(block.Condition, lineage.Features)).ToList();
        foreach (var block in PreviewBlocks) block.MapTexts(Show);
        PreviewStatus = missing.Count == 0 ? "" : $"还有 {missing.Count} 项资料尚未填写：{string.Join("、", missing)}。";
        if (!ModuleResolver.IsVisible(module, lineage) || !Condition.Allows(module.Condition, lineage.Features))
            PreviewStatus += " 此内容不适用于当前预览机型。";
    }

    private ModuleEditorViewModel CreateEditor(Module module, string? info = null) => new(
        services,
        module.Type,
        module.Title,
        module.Blocks.Select(block => block.Clone()),
        module.Condition,
        info ?? $"编辑共享章节内容（当前 v{module.Version}）。",
        moduleKey: module.Key,
        displayValues: _previewValues,
        preserveAutomaticFields: true,
        displayFeatures: _previewFeatures);

    private void SetModuleChapter(ManualChapter chapter)
    {
        _suppressChapterSelection = true;
        try
        {
            ModuleChapter = ChapterChoices.First(choice => (ManualChapter)choice.Value == chapter);
        }
        finally
        {
            _suppressChapterSelection = false;
        }
        OnPropertyChanged(nameof(IsClassificationDirty));
    }

    private void RefreshChapterSummary()
    {
        ChapterLabel = ChapterChoices.First(choice => (ManualChapter)choice.Value == _loadedChapter).Label;
        ChapterSourceText = _module is not null && _explicitChapterModules.Contains(_module.Id)
            ? "已人工归类"
            : _module?.BaseModuleId is not null ? "沿用共用内容归属，可手动调整" : "系统建议归属，可手动调整";
    }

    private void RefreshScopeSummary()
    {
        if (_module is null)
        {
            ScopeSummary = "";
            return;
        }
        var scope = Scope?.Value is ModuleScope selectedScope ? selectedScope : _module.Scope;
        ScopeSummary = scope switch
        {
            ModuleScope.Series => $"系列共享：{Series?.Label ?? "尚未选择系列"}",
            ModuleScope.Machine => $"仅机型：{MachineChoice?.Label ?? "尚未选择机型"}"
                + (_module.BaseModuleId is null ? "" : "（覆盖共享内容）"),
            _ => "全部机型共享",
        };
    }

    [RelayCommand]
    private void EditContent() => IsEditingContent = Editor is not null && CanEditContent;

    [RelayCommand]
    private async Task EditMachineParameters()
    {
        if (PreviewMachine?.Value is not int id) return;
        if (!await PendingEdits.ResolveAsync(services.Dialogs, this, "填写机型资料前，要保存当前修改吗？")) return;
        editMachine?.Invoke(id);
    }

    [RelayCommand] private async Task SaveSettings() => await SaveAllPendingAsync();

    [RelayCommand]
    private async Task CancelContent()
    {
        if (_module is null || Editor is null)
            return;
        if (!Editor.IsDirty)
        {
            IsEditingContent = false;
            ReturnIfRequested();
            return;
        }
        var decision = await services.Dialogs.AskSaveAsync("正文尚未保存", $"要保存「{Editor.Title}」的正文修改吗？");
        if (decision == SaveDecision.Cancel)
            return;
        if (decision == SaveDecision.Save)
        {
            if (await SaveCoreAsync())
            {
                IsEditingContent = false;
                ReturnIfRequested();
            }
            return;
        }
        Editor = CreateEditor(_module);
        IsEditingContent = false;
        Status = "已放弃正文修改。";
        ReturnIfRequested();
    }

    [RelayCommand]
    private async Task SaveClassification()
    {
        if (Editor?.IsDirty == true || HasMetadataChanges)
        {
            var decision = await services.Dialogs.AskSaveAsync("正文或高级设置尚未保存", "归类后当前内容可能离开这个列表，要先保存其他修改吗？");
            if (decision == SaveDecision.Cancel)
                return;
            if (decision == SaveDecision.Save && !await SaveCoreAsync())
                return;
        }
        await SaveClassificationCoreAsync(realignList: true);
    }

    private async Task<bool> SaveClassificationCoreAsync(bool realignList)
    {
        var selectedChapter = ModuleChapter;
        if (_module is null || selectedChapter?.Value is not ManualChapter chapter || !IsClassificationDirty)
            return true;
        try
        {
            var label = selectedChapter.Label;
            services.ChapterCatalog.SetChapter(_module.Id, chapter);
            _loadedChapter = chapter;
            _chapterByModule[_module.Id] = chapter;
            _explicitChapterModules.Add(_module.Id);
            RefreshChapterSummary();
            OnPropertyChanged(nameof(IsClassificationDirty));
            if (realignList)
            {
                Refresh(null);
                if (Items.FirstOrDefault() is { } first)
                    SelectAndLoad(first);
                else
                    ClearSelection();
            }
            Status = $"已归入「{label}」。归类不会改变内容版本。";
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法保存章节归类", ex.Message);
            return false;
        }
    }

    [RelayCommand]
    private async Task Save()
    {
        if (await SaveAllPendingAsync())
        {
            IsEditingContent = false;
            Status = "已保存。所有使用这段内容的手册都会显示新内容；已发行的版本不受影响。";
            ReturnIfRequested();
        }
    }

    private async Task<bool> SaveAllPendingAsync()
    {
        if (Editor?.IsDirty == true || (_module is not null && Snapshot() != _snapshot))
        {
            if (!await SaveCoreAsync())
                return false;
        }
        return !IsClassificationDirty || await SaveClassificationCoreAsync(realignList: true);
    }

    /// <summary>Writes the form; returns false when the library refused the change.</summary>
    private async Task<bool> SaveCoreAsync()
    {
        if (_module is null || Editor is null)
            return false;
        if (!Editor.IsDirty && Snapshot() == _snapshot) return true;
        var pendingChapter = ModuleChapter?.Value as ManualChapter?;
        try
        {
            var edited = new Module
            {
                Id = _module.Id,
                Key = Key,
                Title = Editor.BuildTitle(),
                Type = _module.Type,
                Scope = (ModuleScope)(Scope?.Value ?? _module.Scope),
                SeriesId = Series?.Value as int?,
                MachineId = MachineChoice?.Value as int?,
                SortOrder = SortOrder,
                Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes,
                Blocks = Editor.BuildBlocks(),
                Condition = Editor.BuildCondition(),
            };
            var saved = services.Library.Save(edited, services.Author);
            Refresh(saved.Id);
            Load(saved.Id);
            if (pendingChapter is ManualChapter chapter && chapter != _loadedChapter)
                SetModuleChapter(chapter);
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
    private async Task Rollback()
    {
        if (_module is null || SelectedRevision is not { } revision)
            return;
        var targetId = _module.Id;
        if (!await PendingEdits.ResolveAsync(services.Dialogs, this, "恢复历史内容前，要保存当前修改吗？")) return;
        if (_module?.Id != targetId) return;
        if (!await services.Dialogs.ConfirmAsync("回滚", $"用 v{revision.Version} 的内容建立新版本？历史记录会保留。"))
            return;
        try
        {
            var saved = services.Library.Rollback(_module.Id, revision.Version, services.Author);
            Refresh(saved.Id);
            Load(saved.Id);
            Status = $"已回滚，当前为 v{saved.Version}。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法回滚", ex.Message);
        }
    }

    [RelayCommand]
    private async Task New()
    {
        if (!await PendingEdits.ResolveAsync(services.Dialogs, this, "新建模块前，要保存当前模块未保存的修改吗？"))
            return;
        if (await services.Dialogs.AskAsync("新建章节内容", "内容标题", "") is not { } form)
            return;
        var type = (ManualChapter)ChapterFilter.Value switch
        {
            ManualChapter.Hmi => ModuleType.Screen,
            ManualChapter.Fault => ModuleType.FaultTable,
            ManualChapter.Parts => ModuleType.Bom,
            _ => ModuleType.Text,
        };
        var module = services.Library.Create(new Module
        {
            Key = $"custom.{Guid.NewGuid():N}"[..15],
            Title = form.Text,
            Type = type,
            Scope = ModuleScope.Builtin,
            Blocks = type switch
            {
                ModuleType.Screen => [new ScreenBlock()],
                ModuleType.FaultTable => [new TableBlock { Header = ["故障信息", "可能原因", "排除方法"], Rows = [["", "", ""]] }],
                ModuleType.Bom => [new TableBlock { Header = ["料号", "名称", "规格", "数量"], Rows = [["", "", "", ""]] }],
                _ => [new ParagraphBlock()],
            },
        }, services.Author);
        var newChapter = (ManualChapter)ChapterFilter.Value;
        services.ChapterCatalog.SetChapter(module.Id, newChapter);
        Search = "";
        Refresh(module.Id);
        Load(module.Id);
        IsEditingContent = true;
        Status = newChapter == ManualChapter.Unclassified
            ? "已建立为未归类内容。请在上方选择实际所属章节并保存归类。"
            : $"已建立并归入「{ChapterLabel}」，请填写内容。";
    }

    /// <summary>Saves the shared library (not machines or manuals) as a pack for another computer or as a copy.</summary>
    [RelayCommand]
    private async Task ExportPack()
    {
        var name = $"模块库包-{DateTime.Now:yyyyMMdd}.zip";
        if (await services.Dialogs.SaveFileAsync("导出模块库包", name, "模块库包", "zip", services.Paths.ExportsDir) is not { } path)
            return;
        try
        {
            var pack = services.LibraryPack.Export(path, services.Author);
            Status = $"已导出模块库包：模块 {pack.Modules}，骨架 {pack.Templates}，释义 {pack.Labels}，句式 {pack.Patterns}，术语 {pack.Terms}，图片 {pack.Assets}。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("导出失败", ex.Message);
        }
    }

    [RelayCommand]
    private async Task ImportPack()
    {
        if (await services.Dialogs.PickFileAsync("导入模块库包", "模块库包", ["*.zip"]) is { } path)
            await ImportPackAsync(path);
    }

    /// <summary>Shows what the pack would change, then merges it after confirmation.</summary>
    public async Task ImportPackAsync(string path)
    {
        PackReport preview;
        try
        {
            preview = services.LibraryPack.Preview(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or System.Text.Json.JsonException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法读取模块库包", ex.Message);
            return;
        }
        if (preview.Changes == 0 && preview.Categories.All(c => c.Conflicts == 0))
        {
            Status = "模块库包中的内容与本机相同，没有需要导入的。";
            return;
        }
        if (!await PendingEdits.ResolveAsync(services.Dialogs, this, "导入模块库包前，要保存当前模块未保存的修改吗？"))
            return;
        var source = preview.Manifest;
        if (!await services.Dialogs.ConfirmAsync("导入模块库包",
                $"来自 {source.Author ?? "未署名"}，{source.CreatedAt:yyyy-MM-dd HH:mm}（ManualStudio {source.AppVersion}）。将会：\n{Describe(preview)}\n\n"
                + "已有的模块会生成新版本（旧版本保留，可以回滚）；释义的旧说明保留在修改历史中；术语只补空白，不覆盖本机已有的译名；同名但内容不同的骨架以新名称导入。",
                "导入"))
            return;
        var report = services.LibraryPack.Import(path, services.Author);
        Activate();
        Status = "已导入模块库包：" + Describe(report).Replace("\n", "；");
        if (report.Notes.Count > 0)
            await services.Dialogs.ShowMessageAsync("导入说明", string.Join("\n", report.Notes.Take(30)) + (report.Notes.Count > 30 ? "\n……" : ""));
    }

    private static string Describe(PackReport report) => string.Join("\n", report.Categories
        .Where(c => c.Added + c.Updated + c.Conflicts > 0)
        .Select(c => $"{c.Name}：新增 {c.Added}" + (c.Updated > 0 ? $"，更新 {c.Updated}" : "") + (c.Conflicts > 0 ? $"，冲突 {c.Conflicts}" : "")));

    [RelayCommand]
    private async Task Delete()
    {
        if (_module is null)
            return;
        var targetId = _module.Id;
        if (!await PendingEdits.ResolveAsync(services.Dialogs, this, "删除内容前，要保存当前修改吗？")) return;
        if (_module?.Id != targetId) return;
        if (!await services.Dialogs.ConfirmAsync("删除模块", $"删除模块「{_module.Title}」及其全部历史版本？", "删除"))
            return;
        if (services.Library.Delete(_module.Id) is { } reason)
        {
            await services.Dialogs.ShowMessageAsync("无法删除", reason);
        }
        else
        {
            _module = null;
            Editor = null;
            PreviewBlocks = [];
            Refresh(null);
        }
    }
}
