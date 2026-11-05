using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using Avalonia.Media;
using ManualStudio.Data;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using ManualStudio.Ocr;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class OcrCalibrationUiTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Real_navigation_strip_displays_six_crops_and_exports_the_same_png_bytes()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ManualStudio.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var artifacts = Path.Combine(root.FullName, "out", "ocr-original-size-acceptance");
        Directory.CreateDirectory(artifacts);
        var data = Directory.CreateTempSubdirectory("ms-ocr-ui-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var services = AppServices.Create(_ => new FakeChatClient("{}"));
                var vm = new OcrAccuracyViewModel(services);
                var window = new Window
                {
                    Width = 1440, Height = 1280, Title = "OCR calibration acceptance",
                    Content = new OcrAccuracyView { DataContext = vm },
                };
                var dialogs = new AutoDialogs(new DialogService(window)) { NextFolder = artifacts };
                services.Dialogs = dialogs;
                window.Show();
                try
                {
                    var stopwatch = Stopwatch.StartNew();
                    await vm.LoadImageBytesAsync(await File.ReadAllBytesAsync(Path.Combine(root.FullName, "samples", "hmi-navigation-strip.png")));
                    stopwatch.Stop();
                    Assert.Equal(6, vm.Segments.Count);
                    Assert.All(vm.Segments, s => Assert.NotNull(s.Preview));
                    Assert.Equal(1, vm.Segments[0].InlineScale);
                    Assert.Equal(1, vm.Segments[0].DetailScale);
                    Assert.Equal(81, vm.Segments[0].InlineWidth);
                    Assert.Equal(81, vm.Segments[0].DetailWidth);
                    Assert.True(vm.CanExportSegments);
                    var before = Directory.GetDirectories(artifacts).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    await vm.ExportSegmentsCommand.ExecuteAsync(null);
                    Assert.False(vm.IsBusy);
                    var exported = Assert.Single(Directory.GetDirectories(artifacts), p => !before.Contains(p));
                    var files = Directory.GetFiles(exported, "*.png").Order().ToArray();
                    Assert.Equal(6, files.Length);
                    for (var i = 0; i < files.Length; i++)
                        Assert.Equal(vm.Segments[i].ImagePng, await File.ReadAllBytesAsync(files[i]));
                    await File.WriteAllTextAsync(Path.Combine(artifacts, "results.json"), JsonSerializer.Serialize(new
                    {
                        image = "samples/hmi-navigation-strip.png", engine = "real local PaddleOCR PP-OCRv5",
                        elapsedMilliseconds = stopwatch.ElapsedMilliseconds, exportDirectory = exported,
                        details = vm.EngineDetails,
                        segments = vm.Segments.Select(s => new { s.Index, s.Box, s.Text, s.RawText, s.Score, s.Badge, s.Readings }),
                    }, new JsonSerializerOptions { WriteIndented = true }));
                    Dispatcher.UIThread.RunJobs();
                    window.CaptureRenderedFrame()!.Save(Path.Combine(artifacts, "calibration.png"), new PngBitmapEncoderOptions());
                    var openPreview = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                        button => ReferenceEquals(button.Tag, vm.Segments[0]));
                    openPreview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    var detail = Assert.Single(window.OwnedWindows);
                    var detailImage = Assert.Single(detail.GetVisualDescendants().OfType<Image>());
                    Assert.Equal(81, detailImage.Width);
                    Assert.Equal(38, detailImage.Height);
                    Assert.Equal(BitmapInterpolationMode.None, RenderOptions.GetBitmapInterpolationMode(detailImage));
                    var zoom = Assert.Single(detail.GetVisualDescendants().OfType<ComboBox>());
                    Assert.Equal(0, zoom.SelectedIndex);
                    zoom.SelectedIndex = 3;
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(324, detailImage.Width);
                    Assert.Equal(152, detailImage.Height);
                    zoom.SelectedIndex = 0;
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(81, detailImage.Width);
                    detail.CaptureRenderedFrame()!.Save(Path.Combine(artifacts, "enlarged-preview.png"), new PngBitmapEncoderOptions());
                    detail.Close();
                    Dispatcher.UIThread.RunJobs();
                    Assert.NotNull(vm.Segments[0].Preview);
                    var oldSegments = vm.Segments.ToList();
                    vm.ImagePath = Path.Combine(root.FullName, "samples", "a-different-image.png");
                    Assert.Empty(vm.Segments);
                    Assert.Empty(vm.Recognized);
                    Assert.False(vm.CanExportSegments);
                    Assert.All(oldSegments, segment => Assert.Null(segment.Preview));
                }
                finally
                {
                    foreach (var segment in vm.Segments) segment.Dispose();
                    (services.Ocr as IDisposable)?.Dispose();
                    window.Close();
                }
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
            SqliteConnection.ClearAllPools();
            Directory.Delete(data, recursive: true);
        }
    }
}
