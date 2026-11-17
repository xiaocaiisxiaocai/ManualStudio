using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

public partial class MainWindow : Window
{
    private bool _closeApproved;
    private MainViewModel? _observedModel;
    internal Task CloseAttempt { get; private set; } = Task.CompletedTask;

    public MainWindow()
    {
        InitializeComponent();
        // Selecting an already-selected item does not change PageIndex, so the view model never hears about it. That
        // leaves the sidebar on "手册" while a workbench or reference-import detail page is shown; a click should return.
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

    private void OnNavPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // Clicking 制册 while making a manual must not send the user back to the list.
        if (DataContext is MainViewModel viewModel && Nav.SelectedIndex == viewModel.NavIndex && viewModel.NavIndex != 0)
            _ = viewModel.ReopenCurrentPageAsync();
    }
}
