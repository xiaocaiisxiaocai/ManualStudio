using System.Diagnostics;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models.Local;

namespace ManualStudio.Ocr;

public interface IOcrEngine
{
    Task<IReadOnlyList<OcrText>> RecognizeAsync(string imagePath, CancellationToken cancellationToken = default);
}

/// <summary>Enhanced recognition result: merged texts plus what the engine actually did (variants and counts).</summary>
public sealed record EnhancedOcrResult(
    IReadOnlyList<OcrText> Texts,
    string Details,
    IReadOnlyList<OcrSegment> Segments);

/// <summary>One segmented region of the image (a button, a label) with its own best reading.</summary>
public sealed record OcrSegment(PixelBox Box, string Text, double Score);

/// <summary>Per-segment readings for the calibration UI: the long image split into pieces, explained one by one.</summary>
public sealed record OcrSegmentReading(PixelBox Box, string Text, double Score, string Badge)
{
    public bool HasBadge => Badge.Length > 0;
    public bool Unrecognized => Text.Length == 0;
}

/// <summary>
/// Local OCR with Baidu PaddleOCR (PP-OCRv5 Chinese model, reads Traditional and Simplified Chinese and English).
/// The model loads on first use (a few seconds); one 800×480 HMI screenshot takes several seconds on CPU.
/// </summary>
public sealed class PaddleOcrEngine : IOcrEngine, IDisposable
{
    private const int RecognizeBatchSize = 16;

    private static readonly ILogger Log = AppLog.For("OCR");

    private readonly Lazy<PaddleOcrAll> _ocr = new(() =>
    {
        var started = Stopwatch.GetTimestamp();
        var ocr = new PaddleOcrAll(LocalFullModels.ChineseV5, PaddleDevice.Mkldnn())
        {
            AllowRotateDetection = false,
            Enable180Classification = false,
        };
        Log.LogInformation("OCR 模型（PP-OCRv5）已载入，{Ms} ms", AppLog.Since(started));
        return ocr;
    });

    // PaddleOcrAll is not thread-safe.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<OcrText>> RecognizeAsync(string imagePath, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                using var image = Decode(File.ReadAllBytes(imagePath));
                return Recognize(image);
            }, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Enhanced recognition for hard images: the plain read is tried first, and when it finds little text the image is
    /// re-recognised as upscaled and contrast-enhanced variants. All variants are merged into one result (same physical
    /// text keeps its best reading), so small, low-contrast or unevenly lit screenshots still come out readable.
    /// </summary>
    public Task<EnhancedOcrResult> RecognizeEnhancedAsync(string imagePath, CancellationToken cancellationToken = default) =>
        RunEnhancedAsync(() => Decode(File.ReadAllBytes(imagePath)), cancellationToken);

    /// <summary>Enhanced recognition straight from image bytes (a screenshot pasted from the clipboard).</summary>
    public Task<EnhancedOcrResult> RecognizeEnhancedAsync(byte[] imageBytes, CancellationToken cancellationToken = default) =>
        RunEnhancedAsync(() => Decode(imageBytes), cancellationToken);

    private async Task<EnhancedOcrResult> RunEnhancedAsync(Func<Mat> decode, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                using var image = decode();
                var detections = new List<OcrDetection>();
                var details = new List<string>();
                foreach (var (variant, scale, label) in BuildVariants(image))
                {
                    using var _ = variant;
                    var texts = Recognize(variant)
                        .Select(t => new OcrDetection(t, scale))
                        .ToList();
                    details.Add($"{label}：{texts.Count} 处");
                    detections.AddRange(texts);
                }
                var merged = OcrResultMerger.Merge(detections);
                details.Add($"合并后 {merged.Count} 处");

                // Split the image into its buttons/labels and read each piece separately: a long strip of buttons
                // is explained block by block instead of as one noisy whole.
                var segments = SegmentAndRead(image, cancellationToken);
                if (segments.Count > 0)
                    details.Add($"切分 {segments.Count} 块分别识别");
                Log.LogInformation("OCR 增强：{Details}", string.Join("，", details));
                return new EnhancedOcrResult(merged, $"图片 {image.Width}×{image.Height}；" + string.Join("；", details), segments);
            }, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// OpenCV 切分：二值化后按连通域把图里的按钮／标签切成独立小块，每块单独强放大再识别。
    /// 规则 UI（固定样式的按钮、表格标签）比通用检测模型更准；对稀疏排列的小按钮尤其有效。
    /// </summary>
    private List<OcrSegment> SegmentAndRead(Mat source, CancellationToken cancellationToken)
    {
        var segments = new List<OcrSegment>();
        using var gray = new Mat();
        Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        using var binary = new Mat();
        Cv2.Threshold(gray, binary, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        if (MeanLuminance(source) < 128)
            Cv2.BitwiseNot(binary, binary); // 深底浅字：反相成白底黑字再连块
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(13, 3));
        using var dilated = new Mat();
        Cv2.Dilate(binary, dilated, kernel);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(dilated, labels, stats, centroids, PixelConnectivity.Connectivity8);
        for (var i = 1; i < count; i++)
        {
            var x = stats.At<int>(i, 0);
            var y = stats.At<int>(i, 1);
            var w = stats.At<int>(i, 2);
            var h = stats.At<int>(i, 3);
            var area = stats.At<int>(i, 4);
            if (w < 16 || h < 8 || area < 120)
                continue;
            // 整条按钮栏／整片区域不是单个按钮：它们由整图变体覆盖，切分读法只会片面。
            if (w > source.Width * 0.9 || h > source.Height * 0.9
                || (w > source.Width * 0.6 && h > source.Height * 0.5))
                continue;
            cancellationToken.ThrowIfCancellationRequested();

            var crop = new Rect(x, y, Math.Min(w, source.Width - x), Math.Min(h, source.Height - y));
            using var piece = new Mat(source, crop);
            var factor = Math.Clamp(64.0 / Math.Max(crop.Height, 1), 2.0, 8.0);
            using var scaled = new Mat();
            Cv2.Resize(piece, scaled, default, factor, factor, InterpolationFlags.Cubic);
            var readings = Recognize(scaled);
            var best = readings.OrderByDescending(t => t.Score).FirstOrDefault();
            segments.Add(new OcrSegment(new PixelBox(x, y, w, h),
                best?.Text ?? "", best is null ? 0 : best.Score));
        }
        return segments.OrderBy(s => s.Box.Y).ThenBy(s => s.Box.X).ToList();
    }

    /// <summary>Calibration experiment: one prepared variant (scale / interpolation / sharpening) at a time.</summary>
    public async Task<IReadOnlyList<OcrText>> RecognizeVariantAsync(string imagePath, double scale,
        InterpolationFlags interpolation = InterpolationFlags.Cubic, bool sharpen = false,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                using var image = Decode(File.ReadAllBytes(imagePath));
                using var variant = PrepareVariant(image, scale, interpolation, sharpen);
                return Recognize(variant);
            }, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Calibration experiment: recognise an already prepared Mat directly.</summary>
    public async Task<IReadOnlyList<OcrText>> RecognizeMatAsync(Mat image, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() => Recognize(image), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Mat PrepareVariant(Mat source, double scale, InterpolationFlags interpolation, bool sharpen)
    {
        if (Math.Abs(scale - 1.0) < 0.001 && !sharpen)
            return source.Clone();
        var resized = new Mat();
        Cv2.Resize(source, resized, default, scale, scale, interpolation);
        if (!sharpen)
            return resized;
        var blurred = new Mat();
        Cv2.GaussianBlur(resized, blurred, new Size(0, 0), 2);
        var sharpened = new Mat();
        Cv2.AddWeighted(resized, 1.5, blurred, -0.5, 0, sharpened);
        resized.Dispose();
        blurred.Dispose();
        return sharpened;
    }

    /// <summary>
    /// Recognition variants chosen by the image itself: small screenshots (industrial HMI panels are often
    /// 400–800 px with ~10 px text) are upscaled so the detector can see the strokes; dark-background panels
    /// (blue/black with light text) are inverted towards the white-background documents the model was trained on.
    /// </summary>
    private static IEnumerable<(Mat Image, double Scale, string Label)> BuildVariants(Mat source)
    {
        // Every variant owns its Mat (the caller disposes them); the original is cloned, never yielded directly.
        yield return (source.Clone(), 1.0, "原图");
        var longest = Math.Max(source.Width, source.Height);
        var dark = MeanLuminance(source) < 128;
        if (longest > 0 && longest < 1600)
        {
            var factor = Math.Min(3.0, 1600.0 / longest);
            var scaled = new Mat();
            Cv2.Resize(source, scaled, default, factor, factor, InterpolationFlags.Cubic);
            yield return (scaled, factor, $"放大 {factor:0.0}x");
        }
        if (!dark)
        {
            var enhanced = new Mat();
            using (var gray = new Mat())
            {
                Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
                using var clahe = Cv2.CreateCLAHE(clipLimit: 2.5, tileGridSize: new Size(8, 8));
                clahe.Apply(gray, enhanced);
            }
            var contrast = new Mat();
            Cv2.CvtColor(enhanced, contrast, ColorConversionCodes.GRAY2BGR);
            yield return (contrast, 1.0, "对比度增强");
        }
        else
        {
            var inverted = new Mat();
            Cv2.BitwiseNot(source, inverted);
            yield return (inverted, 1.0, "反色");
        }
    }

    private static double MeanLuminance(Mat source)
    {
        using var gray = new Mat();
        Cv2.CvtColor(source, gray, ColorConversionCodes.BGR2GRAY);
        var mean = Cv2.Mean(gray).Val0;
        return mean;
    }

    private static Mat Decode(byte[] imageBytes)
    {
        var image = Cv2.ImDecode(imageBytes, ImreadModes.Color);
        if (image.Empty())
        {
            Log.LogWarning("OCR 无法解码图片字节（{Bytes} B）", imageBytes.Length);
            throw new InvalidOperationException("无法读取图片数据（不支持的格式或已损坏）。");
        }
        return image;
    }

    private IReadOnlyList<OcrText> Recognize(Mat image)
    {
        var started = Stopwatch.GetTimestamp();
        var result = _ocr.Value.Run(image, RecognizeBatchSize);
        Log.LogInformation("OCR {Width}×{Height}：{Count} 处文字，{Ms} ms", image.Width, image.Height,
            result.Regions.Length, AppLog.Since(started));
        return result.Regions
            .Select(region =>
            {
                var rect = region.Rect.BoundingRect();
                return new OcrText(region.Text.Trim(), double.IsNaN(region.Score) ? 0 : region.Score,
                    new PixelBox(Math.Max(0, rect.X), Math.Max(0, rect.Y), rect.Width, rect.Height));
            })
            .Where(t => t.Text.Length > 0)
            .ToList();
    }

    public void Dispose()
    {
        if (_ocr.IsValueCreated)
            _ocr.Value.Dispose();
        _gate.Dispose();
    }
}
