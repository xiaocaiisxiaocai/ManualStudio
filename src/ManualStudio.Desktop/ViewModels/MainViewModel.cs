using CommunityToolkit.Mvvm.ComponentModel;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>Pages that reload their data each time they are shown.</summary>
public interface IActivatable
{
    void Activate();
}

public sealed partial class MainViewModel : ViewModelBase
{
    private readonly AppServices _services;
    private bool _navigating;

    public MainViewModel(AppServices services)
    {
        _services = services;
        Manuals = new ManualListViewModel(services, this);
        Machines = new MachinesViewModel(services);
        Library = new LibraryViewModel(services, OpenMachineSettings);
        Labels = new LabelsViewModel(services);
        Terms = new TermsViewModel(services);
        Hmi = new HmiCaptureViewModel(services);
        Settings = new SettingsViewModel(services, Library, OpenOcrTool);
        OcrAccuracy = new OcrAccuracyViewModel(services, ShowMaintenanceSettings);
        Maintenance = new MaintenanceViewModel(services, Machines, Library, Labels, Settings, OcrAccuracy);
        CurrentPage = Manuals;
        Manuals.Activate();
    }

    public ManualListViewModel Manuals { get; }
    public MachinesViewModel Machines { get; }
    public LibraryViewModel Library { get; }
    public LabelsViewModel Labels { get; }
    public TermsViewModel Terms { get; }
    public HmiCaptureViewModel Hmi { get; }
    public SettingsViewModel Settings { get; }
    public OcrAccuracyViewModel OcrAccuracy { get; }
    public MaintenanceViewModel Maintenance { get; }
    public IReadOnlyList<string> Pages { get; } =
        ["手册", "维护与配置"];
    public string DataFolder => _services.Paths.Root;

    [ObservableProperty]
    public partial ViewModelBase CurrentPage { get; set; }

    [ObservableProperty]
    public partial int PageIndex { get; set; }

    partial void OnPageIndexChanged(int oldValue, int newValue)
    {
        if (!_navigating)
            _ = NavigateSafeAsync(oldValue, newValue);
    }

    /// <summary>
    /// Navigation runs from a property change, so it cannot await. A failure must not leave the sidebar highlighting a page
    /// that is not on screen, and must not disappear as an unobserved task.
    /// </summary>
    /// <summary>
    /// Clicking the sidebar item that is already selected returns from a detail view (workbench, reference import) and
    /// refreshes the page otherwise. Unsaved edits still go through the shared prompt.
    /// </summary>
    public async Task ReopenCurrentPageAsync()
    {
        try
        {
            if (CurrentPage is IUnsavedWork work
                && !await PendingEdits.ResolveAsync(_services.Dialogs, work, "离开此页面前，要保存当前修改吗？"))
                return;
            if (PageIndex == 0 && CurrentPage is not ManualListViewModel)
            {
                Manuals.Activate();
                CurrentPage = Manuals;
                return;
            }
            if (PageIndex == 1 && CurrentPage is not MaintenanceViewModel)
            {
                CurrentPage = Maintenance;
                Maintenance.Activate();
                return;
            }
            (CurrentPage as IActivatable)?.Activate();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
        }
    }

    private async Task NavigateSafeAsync(int oldIndex, int newIndex)
    {
        try
        {
            await NavigateAsync(oldIndex, newIndex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            SetIndexSilently(oldIndex);
        }
    }

    private async Task NavigateAsync(int oldIndex, int newIndex)
    {
        // Every page that can hold unsaved edits implements IUnsavedWork, so leaving it goes through one shared prompt.
        if (CurrentPage is IUnsavedWork work
            && !await PendingEdits.ResolveAsync(_services.Dialogs, work, "离开此页面前，要保存当前修改吗？"))
        {
            SetIndexSilently(oldIndex);
            return;
        }
        ViewModelBase page = newIndex switch
        {
            1 => Maintenance,
            _ => Manuals,
        };
        (page as IActivatable)?.Activate();
        CurrentPage = page;
    }

    private void SetIndexSilently(int index)
    {
        _navigating = true;
        PageIndex = index;
        _navigating = false;
    }

    public void OpenWorkbench(int manualId)
    {
        SetIndexSilently(0);
        CurrentPage = new WorkbenchViewModel(_services, this, manualId);
    }

    private void OpenMachineSettings(int machineId)
    {
        SetIndexSilently(1);
        CurrentPage = Maintenance;
        Maintenance.SelectedIndex = 0;
        Machines.Activate();
        Machines.SelectedMachine = Machines.Machines.FirstOrDefault(machine => machine.Id == machineId);
    }

    /// <summary>
    /// Opens shared content of a manual in 维护与配置 → 章节内容, ready to edit; saving or cancelling returns to the manual.
    /// Returns false (the manual stays on screen) when the library cannot show that module.
    /// </summary>
    public bool EditSharedSection(WorkbenchViewModel workbench, int moduleId, int nodeId)
    {
        SetIndexSilently(1);
        CurrentPage = Maintenance;
        Maintenance.ShowSection(2);
        if (Library.OpenForEditing(moduleId, workbench.MachineId, () => ReturnToWorkbench(workbench, nodeId)))
            return true;
        SetIndexSilently(0);
        CurrentPage = workbench;
        return false;
    }

    private void ReturnToWorkbench(WorkbenchViewModel workbench, int nodeId)
    {
        SetIndexSilently(0);
        CurrentPage = workbench;
        workbench.ReloadAfterSharedEdit(nodeId);
    }

    public void OpenOcrTool()
    {
        SetIndexSilently(1);
        CurrentPage = OcrAccuracy;
        OcrAccuracy.Activate();
    }

    private void ShowMaintenanceSettings()
    {
        SetIndexSilently(1);
        Maintenance.SelectedIndex = 4;
        CurrentPage = Maintenance;
        Maintenance.Activate();
    }

    public void OpenReferenceImport()
    {
        SetIndexSilently(0);
        var page = new ReferenceImportViewModel(_services, this);
        page.Activate();
        CurrentPage = page;
    }

    public void ShowManuals()
    {
        SetIndexSilently(0);
        Manuals.Activate();
        CurrentPage = Manuals;
    }
}
