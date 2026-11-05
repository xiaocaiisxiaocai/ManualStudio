using ManualStudio.Ocr;
using OpenCvSharp;
using ManualStudio.Core.Content;
using ManualStudio.Language;
using Xunit.Abstractions;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class TinyTextOcrTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [Trait("Category", "Slow")]
    public async Task Real_logo_and_date_are_read_from_pixels_including_one_pixel_clipboard_shift(int shift)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ManualStudio.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        using var original = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(root.FullName, "samples", "hmi-navigation-strip.png")), ImreadModes.Color);
        using var input = new Mat(original.Size(), original.Type(), Scalar.White);
        using (var from = new Mat(original, new Rect(0, 0, original.Width - shift, original.Height)))
        using (var to = new Mat(input, new Rect(shift, 0, original.Width - shift, original.Height)))
            from.CopyTo(to);
        Cv2.ImEncode(".png", input, out var png);
        using var engine = new PaddleOcrEngine();
        var result = await engine.RecognizeEnhancedAsync(png);
        Assert.Equal(6, result.Segments.Count);
        // Use the existing calibration contract (whitespace-insensitive), while keeping the actual spacing in the report.
        output.WriteLine("Logo raw spacing: {0}", result.Segments[0].Text);
        Assert.Contains(TextMatching.Normalize("Symtek Automation Asia"), TextMatching.Normalize(result.Segments[0].Text));
        Assert.Contains("2016/08/04", result.Segments[5].Text);
        Assert.Contains("(Thu) 15:40", result.Segments[5].Text);
        Assert.Null(result.Segments[0].RecognitionWarning);
        Assert.NotNull(result.Segments[5].RecognitionWarning);
        Assert.NotNull(result.Segments[5].RawReadings);
        Assert.Contains(result.Segments[5].RawReadings!, r => r.Text.Contains("88/84"));
        Assert.Null(OcrRegionText.ValidationWarning(result.Segments[5].Text));
        string[] labels = ["自动画面", "数据查看", "手动画面", "参数设置"];
        for (var i = 0; i < labels.Length; i++) Assert.Equal(labels[i], result.Segments[i + 1].Text);
        Assert.Contains("小字复读", result.Details);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_or_corrupt_english_model_keeps_the_primary_reading(bool corrupt)
    {
        var folder = Directory.CreateTempSubdirectory("ocr-model-test-");
        try
        {
            if (corrupt) File.WriteAllText(Path.Combine(folder.FullName, "inference.json"), "broken");
            using var refiner = new TinyTextRefiner(folder.FullName);
            using var image = new Mat(new Size(80, 30), MatType.CV_8UC3, Scalar.White);
            OcrText[] raw = [new("Uncertain", .6, new PixelBox(4, 5, 60, 10))];
            var result = refiner.Refine(image, new PixelBox(0, 0, 80, 30), raw, CancellationToken.None);
            Assert.Equal(raw, result.Texts);
            Assert.True(refiner.ModelMissing);
        }
        finally { folder.Delete(recursive: true); }
    }
}
