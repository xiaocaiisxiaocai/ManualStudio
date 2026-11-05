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
    public ObservableCollection<OcrText> Recognized { get; } = [];
    public ObservableCollection<string> ReportLines { get; } = [];

    [ObservableProperty] public partial string ImagePath { get; set; } = "";
    [ObservableProperty] public partial string ExpectedText { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "选择一张截图（HMI 截图、照片或扫描件），运行 OCR，再粘贴你肉眼读到的期望文本进行比对。";
    [ObservableProperty] public partial string ReportHeadline { get; set; } = "";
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
        Status = "正在加载 OCR 模型并识别（首次运行需要几秒加载模型）…";
        try
        {
            var texts = await services.Ocr.RecognizeAsync(ImagePath);
            Recognized.Clear();
            foreach (var text in texts.OrderByDescending(t => t.Score)) Recognized.Add(text);
            HasResult = Recognized.Count > 0;
            Status = HasResult
                ? $"识别完成：{Recognized.Count} 个文字块。把期望文本粘贴到右侧并点「比对准确度」。"
                : "识别完成：没有读到任何文字（可能是空白图、清晰度过低或非中文／英文内容——当前引擎只支持中文与英文）。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "OCR 识别失败：" + ex.Message;
        }
        finally { IsBusy = false; }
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
        var report = OcrAccuracy.Evaluate(expected, [.. Recognized]);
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
