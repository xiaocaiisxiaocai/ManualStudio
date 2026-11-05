using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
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
        if (FirstImagePath(e) is not { } path || DataContext is not OcrAccuracyViewModel vm)
            return;
        vm.ImagePath = path;
        _ = vm.RunOcrCommand.ExecuteAsync(null);
    }

    private static string? FirstImagePath(DragEventArgs e)
    {
        if (e.DataTransfer.TryGetValue(DataFormat.File) is not { } item)
            return null;
        var path = item.Path.LocalPath;
        return ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()) ? path : null;
    }
}
