using CommunityToolkit.Mvvm.ComponentModel;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>
/// One maintenance entry for the less frequent editors. The existing page view models stay shared with <see cref="MainViewModel"/>,
/// while tab changes retain the same save/discard/cancel contract as top-level navigation.
/// </summary>
public sealed partial class MaintenanceViewModel : ViewModelBase, IActivatable, IUnsavedWork
{
    private readonly AppServices _services;
    private readonly IReadOnlyList<ViewModelBase> _sections;
    private readonly Func<ViewModelBase, bool>? _hasRunningOperation;
    private bool _settingIndex;
    private int _switchVersion;

    public MaintenanceViewModel(AppServices services, MachinesViewModel machines, LibraryViewModel library,
        LabelsViewModel labels, SettingsViewModel settings, OcrAccuracyViewModel ocrAccuracy,
        Func<ViewModelBase, bool>? hasRunningOperation = null)
    {
        _services = services;
        _hasRunningOperation = hasRunningOperation;
        Machines = machines;
        Library = library;
        Labels = labels;
        Settings = settings;
        OcrAccuracy = ocrAccuracy;
        ChapterDefaults = new ChapterDefaultsViewModel(services);
        _sections = [Machines, ChapterDefaults, Library, Labels, Settings];
    }

    public MachinesViewModel Machines { get; }
    public LibraryViewModel Library { get; }
    public LabelsViewModel Labels { get; }
    public SettingsViewModel Settings { get; }
    public OcrAccuracyViewModel OcrAccuracy { get; }
    public ChapterDefaultsViewModel ChapterDefaults { get; }

    [ObservableProperty] public partial int SelectedIndex { get; set; }

    /// <summary>The sidebar picks the group; the tab strip only shows the tabs of that group (机型资料 has two).</summary>
    public bool ShowMachineTabs => SelectedIndex is 0 or 1;
    public bool ShowLibraryTab => SelectedIndex == 2;
    public bool ShowLabelsTab => SelectedIndex == 3;
    public bool ShowSettingsTab => SelectedIndex == 4;
    public bool ShowTabStrip => SelectedIndex is 0 or 1;

    /// <summary>Raised when the tab changes, so the sidebar can follow.</summary>
    public event Action? SelectionChanged;

    private ViewModelBase CurrentSection => _sections[Math.Clamp(SelectedIndex, 0, _sections.Count - 1)];

    public bool HasUnsavedChanges => CurrentSection is IUnsavedWork { HasUnsavedChanges: true };

    public bool CanSave => CurrentSection is not IUnsavedWork work || work.CanSave;
    public bool SavesAutomatically => CurrentSection is IUnsavedWork { SavesAutomatically: true };

    public void DiscardPending()
    {
        if (CurrentSection is IUnsavedWork work) work.DiscardPending();
    }

    public Task<bool> TrySavePendingAsync() => CurrentSection is IUnsavedWork work
        ? work.TrySavePendingAsync()
        : Task.FromResult(true);

    public void Activate() => (CurrentSection as IActivatable)?.Activate();

    partial void OnSelectedIndexChanged(int oldValue, int newValue)
    {
        foreach (var name in new[] { nameof(ShowMachineTabs), nameof(ShowLibraryTab), nameof(ShowLabelsTab), nameof(ShowSettingsTab), nameof(ShowTabStrip) })
            OnPropertyChanged(name);
        SelectionChanged?.Invoke();
        if (!_settingIndex)
            _ = SwitchSafeAsync(oldValue, newValue, ++_switchVersion);
    }

    private async Task SwitchSafeAsync(int oldIndex, int newIndex, int version)
    {
        try
        {
            var oldSection = _sections[Math.Clamp(oldIndex, 0, _sections.Count - 1)];
            if (_hasRunningOperation?.Invoke(oldSection) == true)
            {
                await _services.Dialogs.ShowMessageAsync("操作尚未完成", "当前页签正在处理任务，请等待完成或先取消后再切换。");
                if (version == _switchVersion)
                    SetIndexSilently(oldIndex);
                return;
            }
            if (oldSection is IUnsavedWork work
                && !await PendingEdits.ResolveAsync(_services.Dialogs, work, "切换维护页签前，要保存当前修改吗？"))
            {
                if (version == _switchVersion)
                    SetIndexSilently(oldIndex);
                return;
            }
            if (version == _switchVersion)
                (_sections[Math.Clamp(newIndex, 0, _sections.Count - 1)] as IActivatable)?.Activate();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            if (version == _switchVersion)
                SetIndexSilently(oldIndex);
        }
    }

    /// <summary>Shows a tab without activating it; the caller prepares that page itself.</summary>
    public void ShowSection(int index) => SetIndexSilently(index);

    private void SetIndexSilently(int index)
    {
        _settingIndex = true;
        SelectedIndex = index;
        _settingIndex = false;
    }
}
