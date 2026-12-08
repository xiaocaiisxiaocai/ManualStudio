using ManualStudio.Core.Content;
using ManualStudio.Data.Seed;
using ManualStudio.Language;
using ManualStudio.Ocr;
using Xunit;

namespace ManualStudio.Tests;

/// <summary>Accuracy measurement for the OCR calibration page: alignment, character accuracy and the report lines.</summary>
[Collection(nameof(GlobalLogCollection))] // Paddle's native model registration must not race another real OCR fixture.
public sealed class OcrAccuracyTests
{
    private static OcrText Recognized(string text, int y = 0, double score = 0.95) =>
        new(text, score, new PixelBox(0, y, 50, 20));

    [Fact]
    public void Perfect_recognition_reports_full_accuracy()
    {
        var report = OcrAccuracy.Evaluate(["主畫面", "JOG+ 寸動前進"],
            [Recognized("主畫面", 0), Recognized("JOG+ 寸動前進", 40)]);

        Assert.Equal(1.0, report.CharacterAccuracy, precision: 3);
        Assert.Equal(2, report.Matched);
        Assert.Equal(0, report.Partial);
        Assert.Equal(0, report.Missed);
        Assert.Equal(0, report.Extra);
        Assert.All(report.Lines, l => Assert.Equal("match", l.Status));
    }

    [Fact]
    public void Character_errors_lower_the_accuracy_but_stay_partial()
    {
        var reportWithError = OcrAccuracy.Evaluate(["原點復歸"], [Recognized("原點復旧")]);
        Assert.Equal(0, reportWithError.Matched);
        Assert.Equal(1, reportWithError.Partial);
        Assert.True(reportWithError.CharacterAccuracy is > 0 and < 1);
        Assert.Contains(reportWithError.Lines, l => l.Status == "partial" && l.Similarity is > 0 and < 1);
    }

    [Fact]
    public void Missing_and_extra_lines_are_reported_and_cost_accuracy()
    {
        var report = OcrAccuracy.Evaluate(["主畫面", "警報", "設定"],
            [Recognized("主畫面", 0), Recognized("警報", 40), Recognized("不明浮水印", 80)]);

        Assert.Equal(2, report.Matched);  // 主畫面 and 警報 are exact
        Assert.Equal(1, report.Missed);   // 設定 was expected but never recognised
        Assert.Equal(1, report.Extra);    // 不明浮水印 was recognised but never expected
        Assert.True(report.CharacterAccuracy < 1);
        Assert.Contains(report.Lines, l => l.Status == "miss" && l.Expected == "設定");
        Assert.Contains(report.Lines, l => l.Status == "extra" && l.Recognized == "不明浮水印");
    }

    [Fact]
    public void Normalisation_folds_full_width_and_whitespace_before_comparing()
    {
        // Full-width plus signs and stray spaces must not count as recognition errors.
        var report = OcrAccuracy.Evaluate(["ＪＯＧ＋　寸動"], [Recognized("JOG+寸動")]);
        Assert.Equal(1.0, report.CharacterAccuracy, precision: 3);
        Assert.Equal(1, report.Matched);
    }

    [Fact]
    public void An_empty_expectation_with_recognitions_scores_zero()
    {
        var report = OcrAccuracy.Evaluate([], [Recognized("意外文字")]);
        Assert.Equal(0, report.CharacterAccuracy);
        Assert.Equal(1, report.Extra);
    }

    [Fact]
    public void The_average_confidence_comes_from_the_engine_scores()
    {
        var report = OcrAccuracy.Evaluate(["主畫面"],
            [new OcrText("主畫面", 0.82, new PixelBox(0, 0, 50, 20))]);
        Assert.Equal(0.82, report.AverageConfidence, precision: 3);
    }

    [Fact]
    public void Levenshtein_matches_the_classic_cases()
    {
        Assert.Equal(0, OcrAccuracy.Levenshtein("kitten", "kitten"));
        Assert.Equal(3, OcrAccuracy.Levenshtein("kitten", "sitting"));
        Assert.Equal(1, OcrAccuracy.Levenshtein("原點復歸", "原點復旧"));
        Assert.Equal(2, OcrAccuracy.Levenshtein("", "ab"));
    }

    [Fact]
    public void Alignment_keeps_the_reading_order_and_marks_unmatched_lines()
    {
        var alignment = OcrAccuracy.Align(
            ["A", "B", "C"],
            ["A", "X", "C"]);
        // B and X are not similar, so B is reported missing before the extra X, keeping expected order.
        Assert.Equal([(0, 0), (1, -1), (-1, 1), (2, 2)], alignment);
    }

    /// <summary>
    /// 真实校准（与 HMI 抓取同引擎、同种子截图）：模拟真实用法——用户按截图从上到下把 18 个标签抄成期望文本，
    /// 校准页应给出高字符准确率；少抄一行则恰好报告一次漏识。屏幕上其余文字（数值、状态等）作为误识报告，
    /// 但不拉低字符准确率。
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_real_engine_measures_a_real_hmi_screenshot_against_expected_labels()
    {
        var image = Path.Combine(SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory)!, "assets", "cszr103c-auto.jpg");
        Assert.True(File.Exists(image), image);
        using var engine = new PaddleOcrEngine();
        var texts = await engine.RecognizeAsync(image);
        Assert.True(texts.Count >= 17, $"种子截图应识别出至少 17 个文字块，实际 {texts.Count}");

        string[] labelSet =
        [
            "設備狀態", "總產量", "單位產量", "NG產量", "空載收tray產量", "放板時間", "料號選擇", "整機回原",
            "四軸回原點", "四軸夾爪解除", "橫移夾爪解除", "置載強制完tray", "空載強制滿tray", "ROBOT原點位置",
            "ROBOT準備就緒", "ROBOT心跳", "放板信號", "自動",
        ];
        // 用户按视觉顺序（从上到下）抄写这些标签作为期望；比较按归一化键（大小写／全角已折叠）。
        var labelKeys = labelSet.Select(TextMatching.Normalize).ToHashSet(StringComparer.Ordinal);
        var expected = texts.OrderBy(t => t.Box.Y).ThenBy(t => t.Box.X)
            .Select(t => t.Text.Trim())
            .Where(t => labelKeys.Contains(TextMatching.Normalize(t)))
            .ToList();
        Assert.True(expected.Count >= 17, $"按视觉顺序只找到 {expected.Count} 个标签：{string.Join(" | ", expected)}");

        var report = OcrAccuracy.Evaluate(expected, texts);

        Assert.True(report.CharacterAccuracy >= 0.95, report.Headline);
        Assert.True(report.AverageConfidence >= 0.85, report.Headline);
        Assert.Equal(0, report.Missed);
        Assert.True(report.Extra > 0, "屏幕上的其他文字应作为误识列出（但不影响字符准确率）。");

        // 期望里多写一行图上不存在的文字：度量必须恰好报告一次漏识并降低准确率。
        var withExtraExpectation = OcrAccuracy.Evaluate(expected.Append("這一行圖上不存在").ToList(), texts);
        Assert.Equal(1, withExtraExpectation.Missed);
        Assert.True(withExtraExpectation.CharacterAccuracy < report.CharacterAccuracy);

        // 少抄一行：该行在识别结果中变为误识（extra），不产生漏识。
        var reduced = OcrAccuracy.Evaluate(expected.Skip(1).ToList(), texts);
        Assert.Equal(0, reduced.Missed);
        Assert.Equal(report.Extra + 1, reduced.Extra);
    }

    /// <summary>增强识别（原图+放大+反色合并）后，种子 HMI 截图的全部 18 个标签都必须被读出。</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task Enhanced_recognition_reads_every_label_of_the_seed_hmi_screenshot()
    {
        var image = Path.Combine(SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory)!, "assets", "cszr103c-auto.jpg");
        Assert.True(File.Exists(image), image);
        using var engine = new PaddleOcrEngine();
        var enhanced = await engine.RecognizeEnhancedAsync(image);

        string[] labels =
        [
            "設備狀態", "總產量", "單位產量", "NG產量", "空載收tray產量", "放板時間", "料號選擇", "整機回原",
            "四軸回原點", "四軸夾爪解除", "橫移夾爪解除", "置載強制完tray", "空載強制滿tray", "ROBOT原點位置",
            "ROBOT準備就緒", "ROBOT心跳", "放板信號", "自動",
        ];
        var keys = labels.Select(TextMatching.Normalize).ToHashSet(StringComparer.Ordinal);
        var hits = enhanced.Texts.Count(t => keys.Contains(TextMatching.Normalize(t.Text.Trim())));
        Assert.True(hits >= 18, $"增强识别后标签命中 {hits}/18；{enhanced.Details}");
    }

    /// <summary>
    /// 长图切分：OpenCV 把截图按连通域拆成独立按钮／标签，每块单独强放大识别（95-100%）；
    /// 整条按钮栏与整片区域不作为切分块（由整图变体覆盖）。
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_long_hmi_strip_is_split_into_buttons_read_separately()
    {
        var image = Path.Combine(SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory)!, "assets", "cszr103c-auto.jpg");
        Assert.True(File.Exists(image), image);
        using var engine = new PaddleOcrEngine();
        var enhanced = await engine.RecognizeEnhancedAsync(image);

        Assert.True(enhanced.Segments.Count >= 10, $"切分块数 {enhanced.Segments.Count}；{enhanced.Details}");
        Assert.Contains(enhanced.Segments, s => TextMatching.Normalize(s.Text) == TextMatching.Normalize("手動畫面"));
        Assert.All(enhanced.Segments, s =>
        {
            Assert.False(s.Box.Width > 800 * 0.9, "整条按钮栏不应作为切分块");
            Assert.True(s.Box.Width <= 800 * 0.9 && s.Box.Height <= 480 * 0.9);
        });
        // 每个被识别的块置信度都很高（单独放大识别的效果）。
        var recognized = enhanced.Segments.Where(s => s.Text.Length > 0).ToList();
        Assert.NotEmpty(recognized);
        Assert.True(recognized.Average(s => s.Score) >= 0.9,
            $"切分块平均置信度 {recognized.Average(s => s.Score):P0}");
    }
}
