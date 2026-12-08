using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

public partial class MainWindow : Window
{
    private bool _closeApproved;
    private MainViewModel? _observedModel;
    private int _navIndexOnPointerDown = -1;
    internal Task CloseAttempt { get; private set; } = Task.CompletedTask;

    public MainWindow()
    {
        InitializeComponent();
        // Selecting an already-selected item does not change PageIndex, so the view model never hears about it. That
        // leaves the sidebar on "手册" while a workbench or reference-import detail page is shown; a click should return.
        Nav.AddHandler(PointerPressedEvent, OnNavPointerPressed, RoutingStrategies.Tunnel);
        Nav.AddHandler(PointerReleasedEvent, OnNavPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        Closing += OnWindowClosing;
        DataContextChanged += OnMainViewModelChanged;
    }

    private void OnMainViewModelChanged(object? sender, EventArgs e)
    {
        if (_observedModel is not null) _observedModel.RestoredDataExitPrepared -= DisableRestoredEditors;
        _observedModel = DataContext as MainViewModel;
        if (_observedModel is null) return;
        _observedModel.RestoredDataExitPrepared += DisableRestoredEditors;
        if (_observedModel.IsRestoredDataExitPrepared) DisableRestoredEditors();
    }

    private void DisableRestoredEditors()
    {
        // The old database's forms must remain inert while the completion/restart dialog is open.
        if (Content is Control content) content.IsEnabled = false;
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeApproved || DataContext is not MainViewModel model)
            return;
        // A second X/Alt+F4 while the save dialog is open must not start another prompt.
        if (!CloseAttempt.IsCompleted)
        {
            e.Cancel = true;
            return;
        }
        if (model.CanCloseImmediately) return;
        var decision = model.TryCloseAsync();
        // Automatic saves and headless dialog answers can finish synchronously; use the original closing event then.
        if (decision.IsCompletedSuccessfully)
        {
            e.Cancel = !decision.Result;
            return;
        }
        e.Cancel = true;
        CloseAttempt = CloseAfterSavingAsync(decision);
    }

    private async Task CloseAfterSavingAsync(Task<bool> decision)
    {
        // Complete the cancelled Closing event before attempting a second, approved Close.
        await Task.Yield();
        try
        {
            if (!await decision) return;
            _closeApproved = true;
            Close();
        }
        catch (Exception ex)
        {
            UiLog.Failure(ex);
        }
        finally
        {
            _closeApproved = false;
        }
    }

    private void OnNavPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var clickedItem = (e.Source as Avalonia.Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null;
        _navIndexOnPointerDown = clickedItem && e.GetCurrentPoint(Nav).Properties.IsLeftButtonPressed && DataContext is MainViewModel vm
            ? vm.NavIndex
            : -1;
    }

    private void OnNavPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var downIndex = _navIndexOnPointerDown;
        _navIndexOnPointerDown = -1;
        // Only reopen when clicking the already-selected sidebar item (switching items already navigated via NavIndex).
        // Clicking 制册 while making a manual must not send the user back to the list.
        if (DataContext is MainViewModel viewModel && downIndex == viewModel.NavIndex
            && Nav.SelectedIndex == viewModel.NavIndex && viewModel.NavIndex != 0)
            _ = viewModel.ReopenCurrentPageAsync();
    }
}
