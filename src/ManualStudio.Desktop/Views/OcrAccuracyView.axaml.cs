using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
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

    private static string? FirstImagePath(DragEventArgs e)
    {
        if (e.DataTransfer.TryGetValue(DataFormat.File) is not { } item)
            return null;
        var path = item.Path.LocalPath;
        return ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()) ? path : null;
    }

    private byte[]? TryGetClipboardImageBytes() => ManualStudio.Desktop.Services.ClipboardImage.Read();
}
