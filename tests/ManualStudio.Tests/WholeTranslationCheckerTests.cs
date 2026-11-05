using ManualStudio.Core.Model;
using ManualStudio.Data.Translation;
using Xunit;

namespace ManualStudio.Tests;

/// <summary>Whole-manual synchronisation check: one report instead of hundreds of per-sentence decisions.</summary>
public sealed class WholeTranslationCheckerTests
{
    private static readonly IReadOnlyList<string> Languages = ManualLanguages.Targets;

    private static List<WholeTranslationCell> Complete(int sentences = 2, bool reviewed = true)
    {
        var cells = new List<WholeTranslationCell>();
        for (var i = 0; i < sentences; i++)
            foreach (var language in Languages)
                cells.Add(new WholeTranslationCell($"第 {i} 句說明", language, $"translation {i} {language}", reviewed, "", ""));
        return cells;
    }

    [Fact]
    public void A_complete_manual_passes_one_check_and_can_be_confirmed()
    {
        var report = WholeTranslationChecker.Check(Complete(), Languages);

        Assert.True(report.ReadyToConfirm);
        Assert.Equal(0, report.BlockingCount);
        Assert.Equal(2, report.SegmentCount);
        Assert.Equal(3, report.LanguageCount);
        Assert.Contains(report.Lines, l => l.StartsWith("✓", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.Contains("整册确认", StringComparison.Ordinal));
        Assert.Contains("整册同步检查通过", report.Headline, StringComparison.Ordinal);
    }

    [Fact]
    public void Drafts_do_not_block_the_single_confirmation_they_resolve()
    {
        var report = WholeTranslationChecker.Check(Complete(reviewed: false), Languages);

        Assert.True(report.ReadyToConfirm);
        Assert.Equal(6, report.DraftCount);
        Assert.Equal(0, report.BlockingCount);
        Assert.Contains("草稿", report.Headline, StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_term_and_token_problems_block_the_whole_manual_and_are_listed()
    {
        var cells = Complete();
        cells[0] = cells[0] with { Text = "" };                    // en: missing
        cells[1] = cells[1] with { TermWarning = "⚠ 原點復歸 → homing" }; // th: term mismatch
        cells[2] = cells[2] with { Text = "翻譯少了 {PRESSURE}" };        // vi: invented token

        var report = WholeTranslationChecker.Check(cells, Languages);

        Assert.False(report.ReadyToConfirm);
        Assert.Equal(3, report.BlockingCount);
        Assert.Contains(report.Lines, l => l.StartsWith("✗", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.Contains("缺译：", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.Contains("术语：", StringComparison.Ordinal));
        Assert.Contains(report.Lines, l => l.Contains("变量：", StringComparison.Ordinal));
        Assert.Contains("阻断问题", report.Headline, StringComparison.Ordinal);
    }

    [Fact]
    public void Lost_placeholders_are_detected_across_the_whole_manual()
    {
        var cells = new List<WholeTranslationCell>
        {
            new("壓力為 {PRESSURE} MPa", ManualLanguages.English, "The pressure is 0.5 MPa", true, "", ""),
        };
        var report = WholeTranslationChecker.Check(cells, [ManualLanguages.English]);
        Assert.False(report.ReadyToConfirm);
        Assert.Contains(report.Lines, l => l.Contains("缺少「{PRESSURE}」", StringComparison.Ordinal));
    }
}
