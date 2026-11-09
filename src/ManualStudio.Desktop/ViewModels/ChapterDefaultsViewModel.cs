using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

public sealed partial class ChapterDefaultsViewModel(AppServices services) : ViewModelBase, IActivatable
{
    public ObservableCollection<Machine> Machines { get; } = [];
    public ObservableCollection<Module> Actions { get; } = [];
    public ObservableCollection<Module> Faults { get; } = [];
    public ObservableCollection<Module> SelectedActions { get; } = [];
    public ObservableCollection<Module> SelectedFaults { get; } = [];
    [ObservableProperty] public partial Machine? SelectedMachine { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";
    public void Activate()
    {
        var id = SelectedMachine?.Id;
        Machines.Clear();
        foreach (var machine in services.Machines.List()) Machines.Add(machine);
        SelectedMachine = Machines.FirstOrDefault(m => m.Id == id) ?? Machines.FirstOrDefault();
        Load();
    }
    partial void OnSelectedMachineChanged(Machine? value) => Load();
    private void Load()
    {
        Actions.Clear(); Faults.Clear(); SelectedActions.Clear(); SelectedFaults.Clear();
        if (SelectedMachine is null) return;
        var binding = services.SixChapterManuals.GetBindings(SelectedMachine.Id);
        foreach (var module in services.SixChapterManuals.ListCandidates(SelectedMachine.Id, SixChapterSection.Action))
        { Actions.Add(module); if (binding.ActionModuleIds.Contains(module.Id)) SelectedActions.Add(module); }
        foreach (var module in services.SixChapterManuals.ListCandidates(SelectedMachine.Id, SixChapterSection.Fault))
        { Faults.Add(module); if (binding.FaultModuleIds.Contains(module.Id)) SelectedFaults.Add(module); }
        Status = "选择可共用的模块并保存。下次新建该机型手册时自动带入。";
    }
    [RelayCommand] private void Save()
    {
        if (SelectedMachine is null) return;
        try
        {
            services.SixChapterManuals.SetBindings(SelectedMachine.Id,
                SelectedActions.Select(m => m.Id).ToList(), SelectedFaults.Select(m => m.Id).ToList());
            Status = "该机型的第2、4章默认内容已保存。";
        }
        catch (InvalidOperationException ex) { Status = ex.Message; }
    }
}
