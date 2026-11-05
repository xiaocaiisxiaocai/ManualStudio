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

/// <summary>Original region pixels and every reading; Score is the mean of the individual line scores.</summary>
public sealed record OcrSegment(PixelBox Box, string Text, double Score,
    byte[]? ImagePng = null, IReadOnlyList<OcrText>? Readings = null, string? RecognitionWarning = null,
    IReadOnlyList<OcrText>? RawReadings = null);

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
    private readonly TinyTextRefiner _tinyText = new();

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
                if (_tinyText.LinesRead > 0) details.Add($"本地英文/数字小字复读 {_tinyText.LinesRead} 行");
                if (_tinyText.ModelMissing) details.Add("英文增强模型不可用，保留原始识别结果");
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
    /// Detect full controls first, preserve original pixels, and read every line inside each region.
    /// </summary>
    private List<OcrSegment> SegmentAndRead(Mat source, CancellationToken cancellationToken)
    {
        var segments = new List<OcrSegment>();
        _tinyText.BeginImage();
        foreach (var box in HmiRegionSegmenter.FindRegions(source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var crop = new Rect(box.X, box.Y, box.Width, box.Height);
            using var piece = new Mat(source, crop);
            var factor = Math.Clamp(128.0 / Math.Max(crop.Height, 1), 1.0, 6.0);
            using var scaled = new Mat();
            Cv2.Resize(piece, scaled, default, factor, factor, InterpolationFlags.Cubic);
            var readings = Recognize(scaled).Select(t => t with
            {
                Box = new PixelBox(box.X + (int)Math.Round(t.Box.X / factor),
                    box.Y + (int)Math.Round(t.Box.Y / factor),
                    Math.Max(1, (int)Math.Round(t.Box.Width / factor)), Math.Max(1, (int)Math.Round(t.Box.Height / factor))),
            }).OrderBy(t => t.Box.Y).ThenBy(t => t.Box.X).ToList();
            var refined = _tinyText.Refine(source, box, readings, cancellationToken);
            Cv2.ImEncode(".png", piece, out var png);
            segments.Add(new OcrSegment(box, OcrRegionText.Compose(refined.Texts),
                refined.Texts.Count == 0 ? 0 : refined.Texts.Average(t => t.Score), png, refined.Texts, refined.Warning, readings));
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
            using var enhanced = new Mat();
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
        _tinyText.Dispose();
        if (_ocr.IsValueCreated)
            _ocr.Value.Dispose();
        _gate.Dispose();
    }
}
