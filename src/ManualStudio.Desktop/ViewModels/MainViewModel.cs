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
    // Background requests keep their page alive until completion. Weak references let closing see those requests even
    // after navigation, without retaining every manual and its images for the lifetime of the application.
    private readonly List<WeakReference<ViewModelBase>> _detailPages = [];
    private readonly HashSet<ViewModelBase> _visitedMaintenancePages = [];

    public MainViewModel(AppServices services)
    {
        _services = services;
        Manuals = new ManualListViewModel(services, this);
        Machines = new MachinesViewModel(services);
        Library = new LibraryViewModel(services, OpenMachineSettings);
        Labels = new LabelsViewModel(services);
        Settings = new SettingsViewModel(services, Library, OpenOcrTool,
            () => HasRunningOperations, PrepareForRestoredDataExit);
        OcrAccuracy = new OcrAccuracyViewModel(services, ShowMaintenanceSettings);
        Maintenance = new MaintenanceViewModel(services, Machines, Library, Labels, Settings, OcrAccuracy, HasRunningOperation);
        Maintenance.SelectionChanged += () => { TrackMaintenancePage(); RefreshNav(); };
        CurrentPage = Manuals;
        Manuals.Activate();
    }

    public ManualListViewModel Manuals { get; }
    public MachinesViewModel Machines { get; }
    public LibraryViewModel Library { get; }
    public LabelsViewModel Labels { get; }
    public SettingsViewModel Settings { get; }
    public OcrAccuracyViewModel OcrAccuracy { get; }
    public MaintenanceViewModel Maintenance { get; }
    /// <summary>
    /// The sidebar: making the manual, the list of manuals and the four places where shared things are kept. They are
    /// views onto the same two pages (manuals, 维护与配置) that the code and tests navigate by <see cref="PageIndex"/>.
    /// </summary>
    public IReadOnlyList<string> Pages { get; } = ["制册", "手册列表", "章节库", "机型资料", "标准释义", "系统设置"];
    public string DataFolder => _services.Paths.Root;

    private int? _lastManualId;
    private bool _navSyncing;

    /// <summary>Which sidebar entry matches what is on screen.</summary>
    public int NavIndex
    {
        get => CurrentPage switch
        {
            WorkbenchViewModel => 0,
            ManualListViewModel or ReferenceImportViewModel => 1,
            _ => PageIndex == 0 ? 1 : Maintenance.SelectedIndex switch { 2 => 2, 0 or 1 => 3, 3 => 4, _ => 5 },
        };
        set
        {
            if (_navSyncing || value == NavIndex) return;
            _ = GoToNavAsync(value);
        }
    }

    private void RefreshNav()
    {
        _navSyncing = true;
        OnPropertyChanged(nameof(NavIndex));
        _navSyncing = false;
    }

    private async Task GoToNavAsync(int index)
    {
        try
        {
            if (await BlockNavigationIfBusyAsync())
            {
                RefreshNav();
                return;
            }
            if (CurrentPage is IUnsavedWork work
                && !await PendingEdits.ResolveAsync(_services.Dialogs, work, "离开此页面前，要保存当前修改吗？"))
            {
                RefreshNav();
                return;
            }
            switch (index)
            {
                case 0 when _lastManualId is int id && _services.Manuals.Load(id) is not null:
                    OpenWorkbench(id);
                    break;
                case 0 or 1:
                    ShowManuals();
                    break;
                default:
                    SetIndexSilently(1);
                    Maintenance.ShowSection(index switch { 2 => 2, 3 => 0, 4 => 3, _ => 4 });
                    CurrentPage = Maintenance;
                    Maintenance.Activate();
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
        }
        RefreshNav();
    }

    partial void OnCurrentPageChanged(ViewModelBase oldValue, ViewModelBase newValue)
    {
        if (!ReferenceEquals(oldValue, newValue))
        {
            if (oldValue is WorkbenchViewModel oldWorkbench && !HasRunningOperation(oldWorkbench))
                oldWorkbench.Dispose();
            else if (oldValue is ReferenceImportViewModel oldImport && !HasRunningOperation(oldImport))
                oldImport.ReleasePreviewImages();
        }
        TrackMaintenancePage();
        _detailPages.RemoveAll(reference => !reference.TryGetTarget(out _));
        if (newValue is WorkbenchViewModel or ReferenceImportViewModel
            && !_detailPages.Any(reference => reference.TryGetTarget(out var page) && ReferenceEquals(page, newValue)))
            _detailPages.Add(new WeakReference<ViewModelBase>(newValue));
        RefreshNav();
    }

    private ViewModelBase CurrentMaintenancePage => Maintenance.SelectedIndex switch
    {
        0 => Machines,
        1 => Maintenance.ChapterDefaults,
        2 => Library,
        3 => Labels,
        _ => Settings,
    };

    private void TrackMaintenancePage()
    {
        if (CurrentPage is MaintenanceViewModel) _visitedMaintenancePages.Add(CurrentMaintenancePage);
    }

    private IReadOnlyList<ViewModelBase> CloseCandidates()
    {
        // Unvisited editors have not loaded a baseline yet; their default form values must never be saved on exit.
        var pages = new List<ViewModelBase> { CurrentPage is MaintenanceViewModel ? CurrentMaintenancePage : CurrentPage };
        pages.AddRange(_visitedMaintenancePages);
        foreach (var reference in _detailPages)
            if (reference.TryGetTarget(out var page)) pages.Add(page);
        if (OcrAccuracy.IsBusy) pages.Add(OcrAccuracy);
        // Resolve actual editors, not the maintenance wrapper: discard must reach the page which owns the changes.
        return pages.Where(page => page is not MaintenanceViewModel
            // A cancelled tab change can notify SelectionChanged before Settings.Activate loads its built-in rows.
            && (page is not SettingsViewModel settings || settings.GlobalVariables.Count > 0)).Distinct().ToList();
    }

    internal static bool HasRunningOperation(ViewModelBase page) => page switch
    {
        WorkbenchViewModel workbench => workbench.IsAiBusy || workbench.IsImportBusy || workbench.IsExporting || EditorIsBusy(workbench.Editor),
        LibraryViewModel library => EditorIsBusy(library.Editor),
        MachinesViewModel machines => machines.IsReading,
        LabelsViewModel labels => labels.IsAuditing,
        SettingsViewModel settings => settings.IsTesting || settings.IsBackupBusy,
        OcrAccuracyViewModel ocr => ocr.IsBusy,
        ReferenceImportViewModel import => import.IsBusy,
        _ => false,
    };

    private static bool EditorIsBusy(ViewModelBase? editor) => editor is ModuleEditorViewModel module
        && (module.IsDrafting || module.Blocks.OfType<ScreenBlockViewModel>().Any(screen => screen.IsRecognizing));

    internal bool IsRestoredDataExitPrepared { get; private set; }
    internal event Action? RestoredDataExitPrepared;

    // Every editor still represents the previous database. Successful restore must exit without saving any of them.
    internal void PrepareForRestoredDataExit()
    {
        IsRestoredDataExitPrepared = true;
        RestoredDataExitPrepared?.Invoke();
    }

    internal bool CanCloseImmediately => IsRestoredDataExitPrepared || CloseCandidates().All(page => !HasRunningOperation(page)
        && page is not IUnsavedWork { HasUnsavedChanges: true });

    internal bool HasRunningOperations => CloseCandidates().Any(HasRunningOperation);

    internal async Task<bool> TryCloseAsync()
    {
        if (IsRestoredDataExitPrepared) return true;
        try
        {
            if (!await CheckOperationsFinishedAsync()) return false;
            foreach (var page in CloseCandidates())
            {
                if (page is not IUnsavedWork { HasUnsavedChanges: true } work) continue;
                if (!await PendingEdits.ResolveAsync(_services.Dialogs, work, "关闭软件前，要保存当前修改吗？"))
                    return false;
                if (!await CheckOperationsFinishedAsync()) return false;
            }
            return await CheckOperationsFinishedAsync();
        }
        catch (Exception ex)
        {
            UiLog.Failure(ex);
            try
            {
                await _services.Dialogs.ShowMessageAsync("无法关闭", "修改尚未保存，软件保持打开：" + ex.Message);
            }
            catch (Exception dialogError)
            {
                UiLog.Failure(dialogError);
            }
            return false;
        }
    }

    private async Task<bool> CheckOperationsFinishedAsync()
    {
        if (!HasRunningOperations) return true;
        await _services.Dialogs.ShowMessageAsync("操作尚未完成", "正在处理 AI、识别或导入任务，请等待完成后再关闭软件。");
        return false;
    }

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
    private async Task<bool> BlockNavigationIfBusyAsync()
    {
        var active = CurrentPage is MaintenanceViewModel ? CurrentMaintenancePage : CurrentPage;
        if (!HasRunningOperation(active))
            return false;
        await _services.Dialogs.ShowMessageAsync("操作尚未完成", "当前页面正在处理任务，请等待完成或先取消后再切换页面。");
        return true;
    }

    public async Task ReopenCurrentPageAsync()
    {
        try
        {
            if (await BlockNavigationIfBusyAsync())
                return;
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
        if (await BlockNavigationIfBusyAsync())
        {
            SetIndexSilently(oldIndex);
            return;
        }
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
        RefreshNav();
    }

    public void OpenWorkbench(int manualId)
    {
        SetIndexSilently(0);
        _lastManualId = manualId;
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
