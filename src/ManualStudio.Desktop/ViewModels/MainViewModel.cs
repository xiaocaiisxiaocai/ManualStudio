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
        Library = new LibraryViewModel(services);
        Terms = new TermsViewModel(services);
        Translation = new TranslationViewModel(services);
        Hmi = new HmiCaptureViewModel(services);
        Settings = new SettingsViewModel(services);
        Automation = new AutomationTaskViewModel(services, this);
        ReviewPage = new ReviewWorkspaceViewModel(services);
        Knowledge = new KnowledgeSourceViewModel(services);
        ReviewQueue = new ReviewQueueViewModel(services);
        OcrAccuracy = new OcrAccuracyViewModel(services);
        CurrentPage = Manuals;
        Manuals.Activate();
    }

    public ManualListViewModel Manuals { get; }
    public MachinesViewModel Machines { get; }
    public LibraryViewModel Library { get; }
    public TermsViewModel Terms { get; }
    public TranslationViewModel Translation { get; }
    public HmiCaptureViewModel Hmi { get; }
    public SettingsViewModel Settings { get; }
    public AutomationTaskViewModel Automation { get; }
    public ReviewWorkspaceViewModel ReviewPage { get; }
    public KnowledgeSourceViewModel Knowledge { get; }
    public ReviewQueueViewModel ReviewQueue { get; }
    public OcrAccuracyViewModel OcrAccuracy { get; }
    public IReadOnlyList<string> Pages { get; } =
        ["手册", "机型", "模块库", "术语库", "翻译", "人机画面", "设置", "制册任务", "统一审核", "知识源", "待确认", "OCR 校准"];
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
            1 => Machines,
            2 => Library,
            3 => Terms,
            4 => Translation,
            5 => Hmi,
            6 => Settings,
            7 => Automation,
            8 => ReviewPage,
            9 => Knowledge,
            10 => ReviewQueue,
            11 => OcrAccuracy,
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

    public void OpenReferenceImport()
    {
        SetIndexSilently(0);
        var page = new ReferenceImportViewModel(_services, this);
        page.Activate();
        CurrentPage = page;
    }

    public void OpenReview(Guid packageId)
    {
        SetIndexSilently(8);
        CurrentPage = ReviewPage;
        _ = ReviewPage.LoadAsync(packageId);
    }

    public void OpenAutomation()
    {
        SetIndexSilently(7);
        Automation.Activate();
        CurrentPage = Automation;
    }

    public void OpenKnowledge()
    {
        SetIndexSilently(9);
        Knowledge.Activate();
        CurrentPage = Knowledge;
    }

    public void ShowManuals()
    {
        SetIndexSilently(0);
        Manuals.Activate();
        CurrentPage = Manuals;
    }
}
