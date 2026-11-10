using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>Manual list plus the "new manual" form (machine + skeleton → assembled manual).</summary>
public sealed partial class ManualListViewModel(AppServices services, MainViewModel main) : ViewModelBase, IActivatable
{
    public ObservableCollection<ManualSummary> Manuals { get; } = [];
    public ObservableCollection<Machine> Machines { get; } = [];
    public ObservableCollection<ManualTemplate> Templates { get; } = [];

    [ObservableProperty] public partial ManualSummary? SelectedManual { get; set; }
    [ObservableProperty] public partial Machine? NewMachine { get; set; }
    [ObservableProperty] public partial ManualTemplate? NewTemplate { get; set; }
    [ObservableProperty] public partial string NewTitle { get; set; } = "";
    [ObservableProperty] public partial string NewManualNo { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial bool UseCustomTemplate { get; set; }

    public bool IsEmpty => Manuals.Count == 0;

    partial void OnNewMachineChanged(Machine? oldValue, Machine? newValue)
    {
        if (newValue is not null && (string.IsNullOrWhiteSpace(NewTitle)
            || oldValue is not null && NewTitle == ManualTitles.Default(oldValue)))
            NewTitle = ManualTitles.Default(newValue);
    }

    public void Activate()
    {
        Manuals.Clear();
        foreach (var manual in services.Manuals.List())
            Manuals.Add(manual);
        OnPropertyChanged(nameof(IsEmpty));

        var machineId = NewMachine?.Id;
        Machines.Clear();
        foreach (var machine in services.Machines.List())
            Machines.Add(machine);
        NewMachine = Machines.FirstOrDefault(m => m.Id == machineId) ?? Machines.FirstOrDefault();

        var templateId = NewTemplate?.Id;
        Templates.Clear();
        foreach (var template in services.Manuals.Templates())
            Templates.Add(template);
        NewTemplate = Templates.FirstOrDefault(t => t.Id == templateId) ?? Templates.FirstOrDefault();

        if (services.SeedImported)
            Status = "首次启动：已载入内建模块库与示范机型 CSZR-103C。";
    }

    [RelayCommand]
    private async Task Create()
    {
        if (NewMachine is null)
        {
            Status = "请选择机型。";
            return;
        }
        if (string.IsNullOrWhiteSpace(NewTitle))
            NewTitle = ManualTitles.Default(NewMachine);
        try
        {
            int manualId;
            IReadOnlyList<string> warnings;
            if (UseCustomTemplate && NewTemplate is not null)
            {
                var result = services.Manuals.Create(NewMachine.Id, NewTemplate.Id, NewTitle.Trim(), NewManualNo.Trim());
                manualId = result.Manual.Id;
                warnings = result.Warnings;
            }
            else
            {
                var result = services.SixChapterManuals.Create(NewMachine.Id, NewTitle.Trim(), NewManualNo.Trim());
                manualId = result.Manual.Id;
                warnings = result.Warnings;
            }
            main.OpenWorkbench(manualId);
            if (warnings.Count > 0 && main.CurrentPage is WorkbenchViewModel workbench)
                workbench.Status = string.Join(" ", warnings);
        }
        catch (InvalidOperationException ex)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("无法新建手册", ex.Message);
        }
    }

    [RelayCommand]
    private void ReferenceImport() => main.OpenReferenceImport();

    [RelayCommand]
    private void Open(ManualSummary? manual)
    {
        if ((manual ?? SelectedManual) is { } target)
            main.OpenWorkbench(target.Id);
    }

    [RelayCommand]
    private async Task Delete(ManualSummary? manual)
    {
        if ((manual ?? SelectedManual) is not { } target)
            return;
        if (!await services.Dialogs.ConfirmAsync("删除手册", $"删除手册「{target.Title}」？模块库中的内容不会被删除。", "删除"))
            return;
        services.Manuals.Delete(target.Id);
        Activate();
    }
}
