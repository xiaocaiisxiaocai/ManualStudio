using System.Collections.ObjectModel;
using System.IO;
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
public sealed partial class OcrAccuracyViewModel(AppServices services) : ViewModelBase, IActivatable
{
    public ObservableCollection<OcrReading> Recognized { get; } = [];
    public ObservableCollection<OcrSegmentReading> Segments { get; } = [];
    public ObservableCollection<string> ReportLines { get; } = [];
    private IReadOnlyList<OcrText> _recognizedTexts = [];

    [ObservableProperty] public partial string ImagePath { get; set; } = "";
    [ObservableProperty] public partial string ExpectedText { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "选择一张截图（HMI 截图、照片或扫描件），运行 OCR，再粘贴你肉眼读到的期望文本进行比对。";
    [ObservableProperty] public partial string ReportHeadline { get; set; } = "";
    [ObservableProperty] public partial string EngineDetails { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool HasResult { get; set; }

    public void Activate()
    {
    }

    [RelayCommand]
    private async Task PickImageAsync()
    {
        if (await services.Dialogs.PickFileAsync("选择图片", "图片文件", ["*.png", "*.jpg", "*.jpeg", "*.bmp"]) is not { } path)
            return;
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
        IsBusy = true;
        Status = "正在识别（增强模式会尝试原图／放大／对比度增强多个变体，首次需加载模型）…";
        try
        {
            var result = services.Ocr is PaddleOcrEngine engine
                ? await engine.RecognizeEnhancedAsync(ImagePath)
                : new EnhancedOcrResult(await services.Ocr.RecognizeAsync(ImagePath), "", []);
            ApplyResult(result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "OCR 识别失败：" + ex.Message;
        }
        finally { IsBusy = false; }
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
        if (services.Ocr is not PaddleOcrEngine engine)
        {
            Status = "当前 OCR 引擎不支持剪贴板识别。";
            return;
        }
        IsBusy = true;
        Status = "正在识别剪贴板截图…";
        try
        {
            ApplyResult(await engine.RecognizeEnhancedAsync(imageBytes));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "OCR 识别失败：" + ex.Message;
        }
        finally { IsBusy = false; }
    }

    private void ApplyResult(EnhancedOcrResult result)
    {
        Recognized.Clear();
        _recognizedTexts = [.. result.Texts];
        foreach (var text in result.Texts.OrderByDescending(t => t.Score))
            Recognized.Add(new OcrReading(text.Text, text.Score, text.Box, Badge(text.Score)));
        Segments.Clear();
        foreach (var segment in result.Segments)
        {
            var badge = segment.Text.Length == 0 ? "✗ 未识别出文字" : Badge(segment.Score);
            Segments.Add(new OcrSegmentReading(segment.Box, segment.Text, segment.Score, badge));
        }
        HasResult = Recognized.Count > 0;
        EngineDetails = result.Details;
        var unreliable = result.Texts.Count(t => t.Score < ElementArt.WarnConfidence);
        Status = HasResult
            ? Recognized.Count <= 2 && IsTinyImage(result.Details)
                ? $"识别完成：{Recognized.Count} 个文字块。注意：这张图本身非常小，可能只包含这一点内容；要校准整屏识别请拖入完整的屏幕截图。"
                : $"识别完成：合并后 {Recognized.Count} 个文字块。把期望文本粘贴到右侧并点「比对准确度」。"
                + (unreliable > 0
                    ? $" 注意：{unreliable} 处置信度低于 {ElementArt.WarnConfidence:P0}（识别可能不准——例如粗体大字 logo 常被读错），请以期望文本比对结果为准。"
                    : "")
            : "增强识别后仍没有读到文字：请确认图片包含中文或英文文字；手机拍摄的设备屏请尽量正对屏幕、避免反光。";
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
        var report = OcrAccuracy.Evaluate(expected, _recognizedTexts);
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
