using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Desktop.Views;

public partial class OcrAccuracyView : UserControl
{
    private static readonly IReadOnlyList<string> ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp"];

    public OcrAccuracyView() => InitializeComponent();

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = FirstImagePath(e) is null ? DragDropEffects.None : DragDropEffects.Copy;
    }

    /// <summary>Dropping an image anywhere on the page sets it and starts recognition immediately.</summary>
    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (FirstImagePath(e) is not { } path || DataContext is not OcrAccuracyViewModel vm || vm.IsBusy)
            return;
        vm.ImagePath = path;
        _ = vm.RunOcrCommand.ExecuteAsync(null);
    }

    /// <summary>Ctrl+V anywhere on the page pastes a screenshot; text boxes keep their normal paste.</summary>
    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not Key.V || !e.KeyModifiers.HasFlag(KeyModifiers.Control)
            || e.Handled || e.Source is TextBox || DataContext is not OcrAccuracyViewModel vm)
            return;
        e.Handled = true;
        await vm.PasteFromClipboardAsync(TryGetClipboardImageBytes);
    }

    private async void OnPasteButton(object? sender, RoutedEventArgs e)
    {
        if (DataContext is OcrAccuracyViewModel vm)
            await vm.PasteFromClipboardAsync(TryGetClipboardImageBytes);
    }

    /// <summary>
    /// Shows the same native bitmap at an integer logical scale with nearest-neighbour interpolation. The modal owner keeps
    /// the calibration page disabled, so a repeated OCR run cannot dispose the shared bitmap while this window is open.
    /// </summary>
    private async void OnOpenSegment(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: OcrSegmentViewModel { Preview: not null } segment }
            || TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var image = new Image
        {
            Source = segment.Preview,
            Width = segment.DetailWidth,
            Height = segment.DetailHeight,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.None);
        var info = new TextBlock
        {
            Text = $"原图 {segment.Box.Width}×{segment.Box.Height} px",
            Margin = new Thickness(12, 10),
        };
        var zoom = new ComboBox
        {
            ItemsSource = new[] { "100%（原尺寸）", "200%", "300%", "400%" },
            SelectedIndex = 0,
            MinWidth = 150,
            Margin = new Thickness(12, 8),
        };
        zoom.SelectionChanged += (_, _) =>
        {
            var scale = zoom.SelectedIndex + 1;
            if (scale < 1) return;
            image.Width = segment.Box.Width * scale;
            image.Height = segment.Box.Height * scale;
        };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal };
        toolbar.Children.Add(zoom);
        toolbar.Children.Add(info);
        DockPanel.SetDock(toolbar, Dock.Top);
        var panel = new DockPanel();
        panel.Children.Add(toolbar);
        panel.Children.Add(new ScrollViewer
        {
            Content = image,
            Margin = new Thickness(12, 0, 12, 12),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        });
        var dialog = new Window
        {
            Title = $"OCR 分块 #{segment.Index}",
            Width = Math.Clamp(segment.DetailWidth + 52, 520, 1100),
            Height = Math.Clamp(segment.DetailHeight + 92, 320, 760),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = owner.FontFamily,
            Content = panel,
        };
        try
        {
            await dialog.ShowDialog(owner);
        }
        finally
        {
            // The bitmap belongs to OcrSegmentViewModel; the dialog only borrows it.
            image.Source = null;
            dialog.Content = null;
        }
    }

    private static string? FirstImagePath(DragEventArgs e)
    {
        if (e.DataTransfer.TryGetValue(DataFormat.File) is not { } item)
            return null;
        var path = item.Path.LocalPath;
        return ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()) ? path : null;
    }

    private byte[]? TryGetClipboardImageBytes() => ManualStudio.Desktop.Services.ClipboardImage.Read();
}
