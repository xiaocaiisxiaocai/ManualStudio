using ManualStudio.Core.Content;
using ManualStudio.Language;
using ManualStudio.Ocr;
using OpenCvSharp;
using Xunit.Abstractions;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))] // Paddle's native model registration must not race another real OCR fixture.
public sealed class HmiRegionSegmentationTests(ITestOutputHelper output)
{
    private static readonly int[] SampleBoundaries = [0, 81, 158, 236, 314, 392, 475];

    [Fact]
    public void Date_and_time_keep_two_visual_lines_and_impossible_dates_remain_visible()
    {
        OcrText[] readings = [new("2816/88/84", .98, new PixelBox(10, 2, 60, 12)),
            new("15:40", .95, new PixelBox(42, 20, 30, 12)), new("(Thu)", .93, new PixelBox(10, 19, 26, 12))];
        var text = OcrRegionText.Compose(readings);
        Assert.Equal("2816/88/84" + Environment.NewLine + "(Thu) 15:40", text);
        Assert.NotNull(OcrRegionText.ValidationWarning(text));
        Assert.Null(OcrRegionText.ValidationWarning("2016/08/04 (Thu) 15:48"));
        Assert.NotNull(OcrRegionText.ValidationWarning("25:78"));
    }

    [Fact]
    public void Real_navigation_strip_is_split_into_six_ordered_full_height_controls()
    {
        using var source = LoadSample();
        Assert.Equal((475, 38), (source.Width, source.Height));

        var regions = HmiRegionSegmenter.FindRegions(source);

        AssertRegions(regions, SampleBoundaries, source.Height, tolerance: 4);
    }

    [Fact]
    public void Unequal_synthetic_controls_keep_their_real_count_and_widths()
    {
        int[] widths = [47, 91, 63, 118];
        using var source = CreateStrip(widths);
        var boundaries = RunningBoundaries(widths);

        var regions = HmiRegionSegmenter.FindRegions(source);

        AssertRegions(regions, boundaries, source.Height, tolerance: 4);
    }

    [Fact]
    public void One_control_is_not_hard_split_into_six()
    {
        using var source = CreateStrip([137]);

        var regions = HmiRegionSegmenter.FindRegions(source);

        var region = Assert.Single(regions);
        AssertRegions([region], [0, 137], source.Height, tolerance: 4);
    }

    [Fact]
    public void Blank_image_does_not_invent_controls()
    {
        using var blank = new Mat(new Size(475, 38), MatType.CV_8UC3, new Scalar(255, 255, 255));

        var regions = HmiRegionSegmenter.FindRegions(blank);

        Assert.Empty(regions);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Enhanced_paddle_ocr_reads_each_real_control_and_keeps_both_date_time_lines()
    {
        var path = SamplePath();
        using var engine = new PaddleOcrEngine();

        var result = await engine.RecognizeEnhancedAsync(path);

        Assert.Equal(6, result.Segments.Count);
        AssertRegions(result.Segments.Select(s => s.Box).ToList(), SampleBoundaries, 38, tolerance: 4);
        using var original = LoadSample();
        foreach (var segment in result.Segments)
        {
            Assert.NotNull(segment.ImagePng);
            Assert.True(segment.ImagePng.Length > 8, $"区域 {segment.Box} 没有有效 PNG 字节。");
            byte[] pngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
            Assert.True(segment.ImagePng.AsSpan(0, 8).SequenceEqual(pngSignature), $"区域 {segment.Box} 不是 PNG。");
            using var decoded = Cv2.ImDecode(segment.ImagePng, ImreadModes.Color);
            Assert.False(decoded.Empty(), $"区域 {segment.Box} 的 PNG 无法解码。");
            Assert.Equal((segment.Box.Width, segment.Box.Height), (decoded.Width, decoded.Height));
            Assert.True(decoded.Width > 0 && decoded.Height > 0);
            using var expectedPixels = new Mat(original,
                new Rect(segment.Box.X, segment.Box.Y, segment.Box.Width, segment.Box.Height));
            Assert.Equal(0, Cv2.Norm(decoded, expectedPixels, NormTypes.L1));
        }

        string[] navigation = ["自動畫面", "數據查看", "手動畫面", "參數設置"];
        for (var i = 0; i < navigation.Length; i++)
        {
            var segment = result.Segments[i + 1]; // first region is the SAA logo
            var actual = SegmentText(segment);
            Assert.True(Canonical(actual).Contains(Canonical(navigation[i]), StringComparison.Ordinal),
                $"第 {i + 2} 区应识别「{navigation[i]}」，实际：{actual}");
        }

        var dateTime = result.Segments[^1];
        var dateTimeReadings = dateTime.Readings?
            .Where(r => !string.IsNullOrWhiteSpace(r.Text))
            .Select(r => r.Text.Trim())
            .ToList() ?? [];
        output.WriteLine("日期时间区域实际 OCR：{0}", string.Join(" | ", dateTimeReadings));
        Assert.True(dateTimeReadings.Count >= 2,
            $"日期时间区域应保留至少两行识别结果，实际：{string.Join(" | ", dateTimeReadings)}");
    }

    private static string SegmentText(OcrSegment segment)
    {
        var readings = segment.Readings?
            .Where(r => !string.IsNullOrWhiteSpace(r.Text))
            .OrderBy(r => r.Box.Y).ThenBy(r => r.Box.X)
            .Select(r => r.Text.Trim())
            .ToList() ?? [];
        if (!string.IsNullOrWhiteSpace(segment.Text)) readings.Insert(0, segment.Text.Trim());
        return string.Join(" ", readings);
    }

    private static string Canonical(string text) =>
        TextMatching.Normalize(ChineseConverter.Shared.ToTraditional(text));

    private static Mat LoadSample()
    {
        var image = Cv2.ImDecode(File.ReadAllBytes(SamplePath()), ImreadModes.Color);
        Assert.False(image.Empty(), "HMI 导航条样图无法解码。");
        return image;
    }

    private static string SamplePath()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ManualStudio.slnx")))
            root = root.Parent;
        return root is null
            ? throw new DirectoryNotFoundException("找不到 ManualStudio.slnx。")
            : Path.Combine(root.FullName, "samples", "hmi-navigation-strip.png");
    }

    private static Mat CreateStrip(IReadOnlyList<int> widths)
    {
        const int height = 40;
        var total = widths.Sum();
        var image = new Mat(new Size(total, height), MatType.CV_8UC3, new Scalar(0, 0, 0));
        Scalar[] colors =
        [
            new(130, 55, 12),
            new(210, 110, 20),
            new(95, 45, 145),
            new(175, 95, 35),
        ];
        var x = 0;
        for (var i = 0; i < widths.Count; i++)
        {
            var width = widths[i];
            Cv2.Rectangle(image, new Rect(x, 0, width, height), colors[i % colors.Length], -1);
            Cv2.Rectangle(image, new Rect(x, 0, width, height), new Scalar(255, 255, 255), 1);
            Cv2.PutText(image, $"B{i + 1}", new Point(x + 8, 26), HersheyFonts.HersheySimplex,
                0.55, new Scalar(255, 255, 255), 1, LineTypes.AntiAlias);
            if (x > 0)
                Cv2.Line(image, new Point(x, 0), new Point(x, height - 1), new Scalar(0, 0, 255), 2);
            x += width;
        }
        return image;
    }

    private static int[] RunningBoundaries(IReadOnlyList<int> widths)
    {
        var result = new int[widths.Count + 1];
        for (var i = 0; i < widths.Count; i++) result[i + 1] = result[i] + widths[i];
        return result;
    }

    private static void AssertRegions(IReadOnlyList<PixelBox> regions, IReadOnlyList<int> boundaries,
        int imageHeight, int tolerance)
    {
        Assert.Equal(boundaries.Count - 1, regions.Count);
        for (var i = 0; i < regions.Count; i++)
        {
            var box = regions[i];
            Assert.InRange(Math.Abs(box.X - boundaries[i]), 0, tolerance);
            Assert.InRange(Math.Abs(box.X + box.Width - boundaries[i + 1]), 0, tolerance);
            Assert.InRange(box.Y, 0, tolerance);
            Assert.InRange(Math.Abs(box.Y + box.Height - imageHeight), 0, tolerance);
            Assert.True(box.Width > 8 && box.Height > 8, $"区域 {i} 尺寸无效：{box}");
            if (i > 0)
                Assert.True(regions[i - 1].X < box.X, "区域必须从左到右排列且不能重复。");
        }
    }
}
