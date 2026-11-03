using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Data.Seed;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>Library maintenance: edit any module in place (new version), browse history, roll back.</summary>
public sealed partial class LibraryViewModel(AppServices services) : ViewModelBase, IActivatable, IUnsavedWork
{
    private Module? _module;
    private Dictionary<int, string> _machineCodes = [];
    private string _snapshot = "";
    private bool _suppressSelection;

    public IReadOnlyList<Choice> TypeFilters => Labels.AllModuleTypes;
    public IReadOnlyList<Choice> ScopeFilters => Labels.AllScopes;
    public IReadOnlyList<Choice> ScopeChoices => Labels.Scopes;
    public ObservableCollection<LibraryItemViewModel> Items { get; } = [];
    public ObservableCollection<ModuleRevision> Revisions { get; } = [];
    public ObservableCollection<Choice> SeriesChoices { get; } = [];
    public ObservableCollection<Choice> MachineChoices { get; } = [];

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial Choice TypeFilter { get; set; } = Labels.AllModuleTypes[0];
    [ObservableProperty] public partial Choice ScopeFilter { get; set; } = Labels.AllScopes[0];
    [ObservableProperty] public partial LibraryItemViewModel? SelectedItem { get; set; }
    [ObservableProperty] public partial ModuleEditorViewModel? Editor { get; set; }
    [ObservableProperty] public partial string Key { get; set; } = "";
    [ObservableProperty] public partial int SortOrder { get; set; }
    [ObservableProperty] public partial string Notes { get; set; } = "";
    [ObservableProperty] public partial Choice? Scope { get; set; }
    [ObservableProperty] public partial Choice? Series { get; set; }
    [ObservableProperty] public partial Choice? MachineChoice { get; set; }
    [ObservableProperty] public partial ModuleRevision? SelectedRevision { get; set; }
    [ObservableProperty] public partial string UsageText { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";

    public void Activate()
    {
        _machineCodes = services.Machines.List().ToDictionary(m => m.Id, m => m.Code);
        SeriesChoices.Clear();
        foreach (var series in services.Machines.ListSeries())
            SeriesChoices.Add(new Choice(series.Name, series.Id));
        MachineChoices.Clear();
        foreach (var (id, code) in _machineCodes)
            MachineChoices.Add(new Choice(code, id));
        Refresh(SelectedItem?.Module.Id);
        // Re-read the record every time the page is shown: a library import on another page may have changed it.
        if (SelectedItem is { } item)
            Load(item.Module.Id);
        else if (!HasUnsavedChanges)
        {
            _module = null;
            Editor = null;
        }
    }

    partial void OnSearchChanged(string value) => Refresh(SelectedItem?.Module.Id);
    partial void OnTypeFilterChanged(Choice value) => Refresh(SelectedItem?.Module.Id);
    partial void OnScopeFilterChanged(Choice value) => Refresh(SelectedItem?.Module.Id);

    /// <summary>The editor's content plus the metadata fields on the form; both are lost if the page is left without saving.</summary>
    private string Snapshot() => string.Join('\u0001', Key, SortOrder, Notes, Scope?.Value, Series?.Value, MachineChoice?.Value);

    public bool HasUnsavedChanges => Editor?.IsDirty == true || (_module is not null && Snapshot() != _snapshot);

    public async Task<bool> TrySavePendingAsync() => await SaveCoreAsync();

    /// <summary>Rebuilds the list. The editor is left alone, so typing in the search box never discards edits.</summary>
    private void Refresh(int? selectId)
    {
        var query = new ModuleQuery(Search, TypeFilter.Value as ModuleType?, ScopeFilter.Value as ModuleScope?);
        Items.Clear();
        foreach (var module in services.Library.List(query))
        {
            var owner = module.Scope switch
            {
                ModuleScope.Machine => _machineCodes.GetValueOrDefault(module.MachineId ?? 0, "机型") + (module.BaseModuleId is null ? "" : " 覆盖"),
                _ => Labels.Of(module.Scope),
            };
            Items.Add(new LibraryItemViewModel(module, owner));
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
            Editor = null;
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
        if (decision == SaveDecision.Cancel || (decision == SaveDecision.Save && !await SaveCoreAsync()))
        {
            RestoreSelection();
            return;
        }
        Load(target.Module.Id);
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
            return;
        }
        Key = _module.Key;
        SortOrder = _module.SortOrder;
        Notes = _module.Notes ?? "";
        Scope = ScopeChoices.First(c => (ModuleScope)c.Value == _module.Scope);
        Series = SeriesChoices.FirstOrDefault(c => (int)c.Value == _module.SeriesId);
        MachineChoice = MachineChoices.FirstOrDefault(c => (int)c.Value == _module.MachineId);
        var usage = services.Library.UsageCount(moduleId);
        UsageText = usage == 0 ? "目前没有手册使用。" : $"有 {usage} 处手册使用此模块。";
        var info = $"直接编辑模块库：保存后版本号 +1（目前 v{_module.Version}），引用它的手册会收到更新提示。";
        Editor = new ModuleEditorViewModel(services, _module.Type, _module.Title, _module.Blocks.Select(b => b.Clone()), _module.Condition, info);
        Revisions.Clear();
        foreach (var revision in services.Library.Revisions(moduleId))
            Revisions.Add(revision);
        _snapshot = Snapshot();
        Status = "";
    }

    [RelayCommand]
    private async Task Save()
    {
        if (await SaveCoreAsync())
            Status = $"已保存为 v{_module?.Version}。";
    }

    /// <summary>Writes the form; returns false when the library refused the change.</summary>
    private async Task<bool> SaveCoreAsync()
    {
        if (_module is null || Editor is null)
            return false;
        var edited = new Module
        {
            Id = _module.Id,
            Key = Key,
            Title = Editor.Title.Trim(),
            Type = _module.Type,
            Scope = (ModuleScope)(Scope?.Value ?? _module.Scope),
            SeriesId = Series?.Value as int?,
            MachineId = MachineChoice?.Value as int?,
            SortOrder = SortOrder,
            Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes,
            Blocks = Editor.BuildBlocks(),
            Condition = Editor.BuildCondition(),
        };
        try
        {
            var saved = services.Library.Save(edited, services.Author);
            Refresh(saved.Id);
            Load(saved.Id);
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
        if (await services.Dialogs.AskAsync("新建内建模块", "模块标题", "", "模块类型", Labels.ModuleTypes) is not { } form)
            return;
        var type = (ModuleType)form.Choice!;
        var module = services.Library.Create(new Module
        {
            Key = $"custom.{Guid.NewGuid():N}"[..15],
            Title = form.Text,
            Type = type,
            Scope = ModuleScope.Builtin,
            Blocks = type == ModuleType.Screen ? [new ScreenBlock()] : [new ParagraphBlock()],
        }, services.Author);
        Search = "";
        Refresh(module.Id);
        Load(module.Id);
        Status = "已建立。建议把「键」改成有意义的名称（骨架会用它引用模块）。";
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
            Refresh(null);
        }
    }
}
