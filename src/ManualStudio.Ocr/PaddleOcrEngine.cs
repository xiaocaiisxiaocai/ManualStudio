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
            return await Task.Run(() => Recognize(imagePath), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private IReadOnlyList<OcrText> Recognize(string imagePath)
    {
        // Decode from bytes: OpenCV's file reader cannot open paths with Chinese characters on Windows.
        using var image = Cv2.ImDecode(File.ReadAllBytes(imagePath), ImreadModes.Color);
        if (image.Empty())
        {
            Log.LogWarning("OCR 无法解码图片：{File}", Path.GetFileName(imagePath));
            throw new InvalidOperationException($"无法读取图片：{Path.GetFileName(imagePath)}");
        }
        var started = Stopwatch.GetTimestamp();
        var result = _ocr.Value.Run(image, RecognizeBatchSize);
        Log.LogInformation("OCR {File}：{Width}×{Height}，{Count} 处文字，{Ms} ms", Path.GetFileName(imagePath), image.Width, image.Height,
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
