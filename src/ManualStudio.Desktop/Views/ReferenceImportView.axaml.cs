using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.VisualTree;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

public partial class ReferenceImportView : UserControl
{
    /// <summary>Indents rows by section depth.</summary>
    public static IValueConverter IndentMargin { get; } = new FuncValueConverter<double, Thickness>(indent => new Thickness(indent, 2, 0, 2));

    public ReferenceImportView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        (DataContext as ReferenceImportViewModel)?.RestorePreviewImages();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        (DataContext as ReferenceImportViewModel)?.ReleasePreviewImages();
        base.OnDetachedFromVisualTree(e);
    }
}
