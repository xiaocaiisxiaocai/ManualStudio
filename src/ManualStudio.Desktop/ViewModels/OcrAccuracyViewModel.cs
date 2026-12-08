using System.Collections.ObjectModel;
using System.IO;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.Core.Content;
using ManualStudio.Desktop.Services;
using ManualStudio.Ocr;

namespace ManualStudio.Desktop.ViewModels;

/// <summary>
/// OCR 校准页：用当前 OCR 引擎识别一张图，与人工输入的期望文本对比，给出字符准确率、行对齐与逐行差异，
/// 用来回答「当前 OCR 识别度到底怎么样」。
/// </summary>
public sealed partial class OcrAccuracyViewModel(AppServices services, Action? returnToSettings = null) : ViewModelBase, IActivatable
{
    public bool CanReturnToSettings => returnToSettings is not null;
    [RelayCommand] private void BackToSettings() => returnToSettings?.Invoke();
    public ObservableCollection<OcrReading> Recognized { get; } = [];
    public ObservableCollection<OcrSegmentViewModel> Segments { get; } = [];
    public ObservableCollection<string> ReportLines { get; } = [];
    private IReadOnlyList<OcrText> _recognizedTexts = [];
    private CancellationTokenSource? _ocrCts;

    [RelayCommand]
    private void CancelOcr() => _ocrCts?.Cancel();

    [ObservableProperty] public partial string ImagePath { get; set; } = "";
    [ObservableProperty] public partial string ExpectedText { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "选择一张截图（HMI 截图、照片或扫描件），运行 OCR，再粘贴你肉眼读到的期望文本进行比对。";
    [ObservableProperty] public partial string ReportHeadline { get; set; } = "";
    [ObservableProperty] public partial string EngineDetails { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExportSegments))]
    public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool HasResult { get; set; }

    public bool CanExportSegments => !IsBusy && Segments.Any(segment => segment.ImagePng is { Length: > 0 });

    partial void OnImagePathChanged(string value)
    {
        ClearRecognitionResult();
        Status = "图片路径已变更，请运行 OCR。";
    }

    public void Activate()
    {
    }

    [RelayCommand]
    private async Task PickImageAsync()
    {
        if (IsBusy) return;
        if (await services.Dialogs.PickFileAsync("选择图片", "图片文件", ["*.png", "*.jpg", "*.jpeg", "*.bmp"]) is not { } path)
            return;
        if (IsBusy) return;
        ImagePath = path;
    }

    [RelayCommand]
    private async Task RunOcrAsync()
    {
        if (IsBusy) return;
        if (string.IsNullOrWhiteSpace(ImagePath) || !File.Exists(ImagePath))
        {
            Status = "请先选择一张存在的图片。";
            return;
        }
        ClearRecognitionResult();
        using var cts = new CancellationTokenSource();
        _ocrCts = cts;
        IsBusy = true;
        Status = "正在识别（增强模式会尝试原图／放大／对比度增强多个变体，首次需加载模型）…";
        try
        {
            var result = services.Ocr is PaddleOcrEngine engine
                ? await engine.RecognizeEnhancedAsync(ImagePath, cts.Token)
                : new EnhancedOcrResult(await services.Ocr.RecognizeAsync(ImagePath, cts.Token), "", []);
            ApplyResult(result);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Status = "已取消识别。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "OCR 识别失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_ocrCts, cts)) _ocrCts = null;
            IsBusy = false;
        }
    }

    /// <summary>
    /// 粘贴剪贴板截图：字节由视图层从系统剪贴板取出（需要 TopLevel），
    /// 这里只负责识别与结果展示。剪贴板没有图片时提示原因。
    /// </summary>
    public async Task PasteFromClipboardAsync(Func<byte[]?> getClipboardImage)
    {
        if (IsBusy) return;
        var bytes = getClipboardImage();
        if (bytes is null || bytes.Length == 0)
        {
            Status = "剪贴板里没有图片。请先用截图工具（Win+Shift+S）截图，再回到本页按 Ctrl+V。";
            return;
        }
        await LoadImageBytesAsync(bytes);
    }

    /// <summary>Recognising an image pasted from the clipboard (bytes come from the view layer).</summary>
    public async Task LoadImageBytesAsync(byte[] imageBytes)
    {
        if (IsBusy) return;
        ImagePath = "";
        ClearRecognitionResult();
        if (services.Ocr is not PaddleOcrEngine engine)
        {
            Status = "当前 OCR 引擎不支持剪贴板识别。";
            return;
        }
        using var cts = new CancellationTokenSource();
        _ocrCts = cts;
        IsBusy = true;
        Status = "正在识别剪贴板截图…";
        try
        {
            ApplyResult(await engine.RecognizeEnhancedAsync(imageBytes, cts.Token));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Status = "已取消识别。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "OCR 识别失败：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_ocrCts, cts)) _ocrCts = null;
            IsBusy = false;
        }
    }

    private void ApplyResult(EnhancedOcrResult result)
    {
        ClearRecognitionResult();
        _recognizedTexts = [.. result.Texts];
        foreach (var text in result.Texts.OrderByDescending(t => t.Score))
            Recognized.Add(new OcrReading(text.Text, text.Score, text.Box, Badge(text.Score)));
        var index = 0;
        foreach (var segment in result.Segments)
        {
            index++;
            var lowestLineScore = segment.Readings is { Count: > 0 }
                ? segment.Readings.Min(t => t.Score) : segment.Score;
            var badge = segment.Text.Length == 0 ? "✗ 未识别出文字"
                : OcrRegionText.ValidationWarning(segment.Text) ?? segment.RecognitionWarning ?? Badge(lowestLineScore);
            Segments.Add(new OcrSegmentViewModel(index, segment.Box, segment.Text, segment.Score, badge,
                segment.ImagePng, segment.Readings, segment.RawReadings));
        }
        HasResult = Recognized.Count > 0 || Segments.Count > 0;
        OnPropertyChanged(nameof(CanExportSegments));
        EngineDetails = result.Details;
        var unreliable = result.Texts.Count(t => t.Score < ElementArt.WarnConfidence);
        Status = HasResult
            ? Recognized.Count == 0 && Segments.Count > 0
                ? $"已裁切 {Segments.Count} 个分块，但没有识别出文字。分块图片仍保留，可导出后逐张检查。"
            : Recognized.Count <= 2 && IsTinyImage(result.Details)
                ? $"识别完成：{Recognized.Count} 个文字块。注意：这张图本身非常小，可能只包含这一点内容；要校准整屏识别请拖入完整的屏幕截图。"
                : $"识别完成：合并后 {Recognized.Count} 个文字块，裁切 {Segments.Count} 个独立分块。把期望文本粘贴到右侧并点「比对准确度」。"
                + (unreliable > 0
                    ? $" 注意：{unreliable} 处置信度低于 {ElementArt.WarnConfidence:P0}（识别可能不准——例如粗体大字 logo 常被读错），请以期望文本比对结果为准。"
                    : "")
            : "增强识别后仍没有读到文字：请确认图片包含中文或英文文字；手机拍摄的设备屏请尽量正对屏幕、避免反光。";
    }

    private void ClearRecognitionResult()
    {
        foreach (var segment in Segments)
            segment.Dispose();
        Segments.Clear();
        Recognized.Clear();
        ReportLines.Clear();
        _recognizedTexts = [];
        ReportHeadline = "";
        EngineDetails = "";
        HasResult = false;
        OnPropertyChanged(nameof(CanExportSegments));
    }

    [RelayCommand]
    private async Task ExportSegmentsAsync()
    {
        if (!CanExportSegments)
        {
            Status = "当前没有可导出的分块图片。请先运行 OCR。";
            return;
        }
        var snapshot = Segments.Where(item => item.ImagePng is { Length: > 0 })
            .Select(item => (item.Index, item.Box, ImagePng: item.ImagePng!)).ToList();
        var sourcePath = ImagePath;
        var startFolder = string.IsNullOrWhiteSpace(sourcePath)
            ? services.Paths.ExportsDir
            : Path.GetDirectoryName(sourcePath);
        string? output = null;
        IsBusy = true;
        try
        {
            if (await services.Dialogs.PickFolderAsync("选择分块图片导出位置", startFolder) is not { } parent)
                return;
            var sourceName = string.IsNullOrWhiteSpace(sourcePath) ? "剪贴板截图" : Path.GetFileNameWithoutExtension(sourcePath);
            foreach (var invalid in Path.GetInvalidFileNameChars())
                sourceName = sourceName.Replace(invalid, '_');
            sourceName = string.IsNullOrWhiteSpace(sourceName) ? "OCR分块" : sourceName;
            if (sourceName.Length > 40)
                sourceName = sourceName[..40];
            do
            {
                var suffix = Guid.NewGuid().ToString("N")[..8];
                output = Path.Combine(parent, $"{sourceName}-OCR分块-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix}");
            }
            while (Directory.Exists(output));
            Directory.CreateDirectory(output);

            var exported = 0;
            foreach (var segment in snapshot)
            {
                var path = Path.Combine(output, $"{segment.Index:000}_{segment.Box.Width}x{segment.Box.Height}.png");
                await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 81920, useAsync: true);
                await stream.WriteAsync(segment.ImagePng!);
                exported++;
            }
            Status = $"已导出 {exported} 张分块图片到：{output}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            UiLog.Failure(ex);
            Status = "导出分块图片失败：" + ex.Message
                + (output is null ? "" : $" 已写入的文件保留在：{output}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>置信度分档与 HMI 抓取一致：60% 以下会被当噪声过滤，85% 以下需要人工确认。</summary>
    private static string Badge(double score) => score switch
    {
        < ElementArt.LowConfidence => "⚠ 噪声级（HMI 抓取中会被过滤）",
        < ElementArt.WarnConfidence => "⚠ 待确认（识别可能不准）",
        _ => "",
    };

    /// <summary>Details carry the image size as "图片 宽×高"; a tiny image usually holds only one short text.</summary>
    private static bool IsTinyImage(string details)
    {
        var match = System.Text.RegularExpressions.Regex.Match(details, @"图片 (\d+)×(\d+)");
        return match.Success
            && int.TryParse(match.Groups[1].Value, out var width)
            && int.TryParse(match.Groups[2].Value, out var height)
            && Math.Min(width, height) < 100;
    }

    [RelayCommand]
    private void Compare()
    {
        if (IsBusy) return;
        if (!HasResult)
        {
            Status = "请先运行 OCR 识别。";
            return;
        }
        var expected = ExpectedText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (expected.Count == 0)
        {
            Status = "请在右侧输入期望文本（每行一句）。";
            return;
        }
        IReadOnlyList<OcrText> calibrationReadings = Segments.Count > 0
            ? Segments.SelectMany(segment => segment.Readings).ToList()
            : _recognizedTexts;
        var report = OcrAccuracy.Evaluate(expected, calibrationReadings);
        ReportLines.Clear();
        foreach (var line in report.Lines) ReportLines.Add(line.Display);
        ReportHeadline = report.Headline;
        Status = report.CharacterAccuracy switch
        {
            >= 0.98 => "识别度优秀：与期望几乎完全一致。",
            >= 0.9 => "识别度良好：个别字符有误，注意报告中 ≈ 标记的行。",
            >= 0.7 => "识别度一般：请关注漏识（✗）与误识（+）行；图片清晰度或分辨率可能有影响。",
            _ => "识别度较低：建议提高截图分辨率／对比度，或人工核对全部内容。",
        };
    }
}

/// <summary>One OCR reading with its confidence badge (same thresholds as the HMI capture review).</summary>
public sealed record OcrReading(string Text, double Score, PixelBox Box, string Badge)
{
    public bool HasBadge => Badge.Length > 0;
}

/// <summary>One visually ordered crop returned by enhanced OCR, including the exact pixels used for its OCR pass.</summary>
public sealed class OcrSegmentViewModel : IDisposable
{
    public OcrSegmentViewModel(int index, PixelBox box, string text, double score, string badge,
        byte[]? imagePng, IReadOnlyList<OcrText>? readings, IReadOnlyList<OcrText>? rawReadings = null)
    {
        Index = index;
        Box = box;
        Text = text;
        Score = score;
        Badge = badge;
        ImagePng = imagePng;
        Readings = readings ?? [];
        RawText = rawReadings is null ? text : OcrRegionText.Compose(rawReadings);
        InlineScale = 1;
        InlineWidth = Math.Max(1, box.Width) * InlineScale;
        InlineHeight = Math.Max(1, box.Height) * InlineScale;
        DetailScale = 1;
        DetailWidth = Math.Max(1, box.Width) * DetailScale;
        DetailHeight = Math.Max(1, box.Height) * DetailScale;
        if (imagePng is { Length: > 0 })
        {
            try
            {
                using var stream = new MemoryStream(imagePng, writable: false);
                Preview = new Bitmap(stream);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
            {
                UiLog.Failure(ex);
            }
        }
    }

    public int Index { get; }
    public PixelBox Box { get; }
    public string Text { get; }
    public string DisplayText => string.IsNullOrWhiteSpace(Text) ? "（未识别出文字）" : Text;
    public string RawText { get; }
    public string RawTextLabel => "初次识别：" + RawText.Replace(Environment.NewLine, " / ");
    public bool HasRefinement => RawText != Text;
    public double Score { get; }
    public string Badge { get; }
    public bool HasBadge => Badge.Length > 0;
    public byte[]? ImagePng { get; }
    public IReadOnlyList<OcrText> Readings { get; }
    public Bitmap? Preview { get; private set; }
    public int InlineScale { get; }
    public double InlineWidth { get; }
    public double InlineHeight { get; }
    public int DetailScale { get; }
    public double DetailWidth { get; }
    public double DetailHeight { get; }
    public string ScaleLabel => "100% 原尺寸";

    public void Dispose()
    {
        Preview?.Dispose();
        Preview = null;
    }
}
