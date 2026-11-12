using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        // Selecting an already-selected item does not change PageIndex, so the view model never hears about it. That
        // leaves the sidebar on "手册" while a workbench or reference-import detail page is shown; a click should return.
        Nav.AddHandler(PointerReleasedEvent, OnNavPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnNavPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // Clicking 制册 while making a manual must not send the user back to the list.
        if (DataContext is MainViewModel viewModel && Nav.SelectedIndex == viewModel.NavIndex && viewModel.NavIndex != 0)
            _ = viewModel.ReopenCurrentPageAsync();
    }
}
