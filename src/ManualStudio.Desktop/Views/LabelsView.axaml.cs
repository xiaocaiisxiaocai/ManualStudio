using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

public partial class LabelsView : UserControl
{
    public LabelsView()
    {
        InitializeComponent();
    }

    private void OnFindingDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Only a real finding row opens; double-clicking empty list space does nothing.
        if (e.Source is not Visual source || !source.GetSelfAndVisualAncestors().OfType<ListBoxItem>().Any())
            return;
        if (DataContext is LabelsViewModel model)
            model.OpenFindingCommand.Execute(null);
    }
}
