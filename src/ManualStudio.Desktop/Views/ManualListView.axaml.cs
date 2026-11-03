using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

public partial class ManualListView : UserControl
{
    public ManualListView()
    {
        InitializeComponent();
    }

    private void OnManualDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Double-clicking the empty area below the list must not open the previously selected manual.
        if (e.Source is not Visual source || !source.GetSelfAndVisualAncestors().OfType<ListBoxItem>().Any())
            return;
        if (DataContext is ManualListViewModel vm && vm.SelectedManual is { } manual)
            vm.OpenCommand.Execute(manual);
    }
}
