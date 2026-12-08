using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>Machine defaults for new manuals, with explicit selection and a readable preview.</summary>
public sealed partial class ChapterDefaultsViewModel(AppServices services) : ViewModelBase, IActivatable, IUnsavedWork
{
    private bool _loading;
    private string _snapshot = "|";
    private int _switchVersion;
    private bool _configurationNeedsRepair;
    public ObservableCollection<Machine> Machines { get; } = [];
    public ObservableCollection<ChapterContentChoice> Actions { get; } = [];
    public ObservableCollection<ChapterContentChoice> Faults { get; } = [];
    public ObservableCollection<Module> SelectedActions { get; } = [];
    public ObservableCollection<Module> SelectedFaults { get; } = [];
    public ObservableCollection<Block> PreviewBlocks { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial Machine? SelectedMachine { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string PreviewTitle { get; set; } = "选择内容查看预览";
    [ObservableProperty] public partial string PreviewSource { get; set; } = "";
    [ObservableProperty] public partial bool HasPreview { get; set; }
    public bool HasUnsavedChanges => _configurationNeedsRepair || SelectionSnapshot() != _snapshot;
    public bool CanSave => SelectedMachine is not null && HasUnsavedChanges;
    public bool HasActions => Actions.Count > 0;
    public bool HasFaults => Faults.Count > 0;
    public Task<bool> TrySavePendingAsync() => Task.FromResult(SaveCore());
    public void DiscardPending() => Load();
    private string SelectionSnapshot() => string.Join(",", SelectedActions.Select(m => m.Id)) + "|" + string.Join(",", SelectedFaults.Select(m => m.Id));

    public void Activate()
    {
        if (HasUnsavedChanges && !_loading) return;
        var id = SelectedMachine?.Id;
        _loading = true;
        Machines.Clear();
        foreach (var machine in services.Machines.List()) Machines.Add(machine);
        SelectedMachine = Machines.FirstOrDefault(m => m.Id == id) ?? Machines.FirstOrDefault();
        _loading = false;
        Load();
    }

    partial void OnSelectedMachineChanged(Machine? oldValue, Machine? newValue)
    {
        if (!_loading) _ = SwitchMachineAsync(oldValue, newValue, ++_switchVersion);
    }

    private async Task SwitchMachineAsync(Machine? previous, Machine? next, int version)
    {
        if (HasUnsavedChanges)
        {
            var decision = await services.Dialogs.AskSaveAsync("未保存的常用章节", "切换机型前，保存当前机型的常用章节？");
            if (version != _switchVersion) return;
            if (decision == SaveDecision.Cancel || decision == SaveDecision.Save && !SaveCore(previous))
            {
                _loading = true; SelectedMachine = previous; _loading = false;
                return;
            }
        }
        if (version == _switchVersion) Load();
    }

    private void Load()
    {
        _loading = true;
        Actions.Clear(); Faults.Clear(); SelectedActions.Clear(); SelectedFaults.Clear();
        PreviewBlocks.Clear(); HasPreview = false;
        PreviewTitle = "选择内容查看预览"; PreviewSource = "";
        _configurationNeedsRepair = false;
        if (SelectedMachine is not null)
        {
            var binding = services.SixChapterManuals.GetBindings(SelectedMachine.Id);
            var actionModules = services.SixChapterManuals.ListCandidates(SelectedMachine.Id, SixChapterSection.Action);
            var faultModules = services.SixChapterManuals.ListCandidates(SelectedMachine.Id, SixChapterSection.Fault);
            foreach (var module in actionModules) Actions.Add(new ChapterContentChoice(module, this, true, binding.ActionModuleIds.Contains(module.Id)));
            foreach (var module in faultModules) Faults.Add(new ChapterContentChoice(module, this, false, binding.FaultModuleIds.Contains(module.Id)));
            foreach (var id in binding.ActionModuleIds)
                if (actionModules.FirstOrDefault(m => m.Id == id) is { } module) SelectedActions.Add(module);
            foreach (var id in binding.FaultModuleIds)
                if (faultModules.FirstOrDefault(m => m.Id == id) is { } module) SelectedFaults.Add(module);
            var missing = binding.ActionModuleIds.Except(actionModules.Select(m => m.Id)).Count()
                + binding.FaultModuleIds.Except(faultModules.Select(m => m.Id)).Count();
            _configurationNeedsRepair = missing > 0;
            Status = missing > 0 ? $"原配置中有 {missing} 项归属或适用范围需要修正，请重新选择。" : "";
        }
        _loading = false;
        _snapshot = SelectionSnapshot();
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(HasActions));
        OnPropertyChanged(nameof(HasFaults));
        var first = SelectedActions.FirstOrDefault() ?? SelectedFaults.FirstOrDefault()
            ?? Actions.FirstOrDefault()?.Module ?? Faults.FirstOrDefault()?.Module;
        if (first is not null) Preview(first);
    }

    internal void Select(ChapterContentChoice choice)
    {
        if (_loading) return;
        var target = choice.IsAction ? SelectedActions : SelectedFaults;
        if (choice.IsSelected && !target.Any(m => m.Id == choice.Module.Id)) target.Add(choice.Module);
        else if (!choice.IsSelected && target.FirstOrDefault(m => m.Id == choice.Module.Id) is { } old) target.Remove(old);
        Preview(choice.Module);
        Status = "选择已变更，保存后用于今后新建的手册。";
        OnPropertyChanged(nameof(CanSave));
    }

    internal void Preview(Module module)
    {
        PreviewTitle = module.Title;
        PreviewSource = $"版本 {module.Version} · " + (module.Scope == ModuleScope.Builtin ? "共用内容" : module.Scope == ModuleScope.Series ? "系列内容" : "机型内容");
        PreviewBlocks.Clear();
        if (SelectedMachine is not null)
        {
            var manual = new Manual { MachineId = SelectedMachine.Id, Title = "内容预览" };
            ManualTree.AddModule(manual, null, module);
            foreach (var block in services.Manuals.Render(manual).Manual.AllSections().SelectMany(s => s.Blocks)) PreviewBlocks.Add(block);
        }
        HasPreview = true;
    }

    [RelayCommand] private void Save() => SaveCore();

    private bool SaveCore(Machine? machine = null)
    {
        machine ??= SelectedMachine;
        if (machine is null) return false;
        try
        {
            services.SixChapterManuals.SetBindings(machine.Id,
                SelectedActions.Select(m => m.Id).ToList(), SelectedFaults.Select(m => m.Id).ToList());
            _snapshot = SelectionSnapshot();
            _configurationNeedsRepair = false;
            OnPropertyChanged(nameof(CanSave));
            Status = "已保存，此机型的新手册将自动带入所选内容。";
            return true;
        }
        catch (InvalidOperationException ex) { UiLog.Failure(ex); Status = ex.Message; return false; }
    }
}

public sealed partial class ChapterContentChoice(Module module, ChapterDefaultsViewModel owner, bool isAction, bool selected) : ViewModelBase
{
    public Module Module { get; } = module;
    public string Title => Module.Title;
    public bool IsAction { get; } = isAction;
    [ObservableProperty] public partial bool IsSelected { get; set; } = selected;
    partial void OnIsSelectedChanged(bool value) => owner.Select(this);
    [RelayCommand] private void Preview() => owner.Preview(Module);
}
