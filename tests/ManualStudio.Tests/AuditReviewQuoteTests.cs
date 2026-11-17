using ManualStudio.AI;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;

namespace ManualStudio.Tests;

public sealed class AuditReviewQuoteTests
{
    private static RenderedManual Manual(params Block[] blocks) => new()
    {
        Sections = [new RenderedSection { NodeId = 41, Title = "操作", ModuleType = ModuleType.Text, Blocks = [.. blocks] }],
    };

    private static AiFinding Finding(string quote, int? nodeId = 41, string title = "操作") =>
        new(title, quote, "請核對原文。", "修正。", IssueSeverity.Warning, nodeId);

    [Fact]
    public void Bold_and_multiline_quotes_match_the_exact_plain_text_sent_to_ai()
    {
        var manual = Manual(new ParagraphBlock { Text = "請**帶**安全帽。\r\n再按**啟動**鍵。" });
        var sent = Assert.Single(ManualText.Sections(manual)).Text;
        Assert.Equal("請帶安全帽。 / 再按啟動鍵。", sent);

        var found = SixChapterConflictChecks.Locate(manual, [Finding(sent), Finding("請帶安全帽。")]);

        Assert.Equal(2, found.Count);
        Assert.All(found, f => Assert.Equal(41, f.NodeId));
    }

    [Fact]
    public void Numbered_list_table_and_grouped_button_quotes_keep_the_model_representation()
    {
        var manual = Manual(
            new ListBlock { Ordered = true, Items = ["按**啟動**鍵。"] },
            new TableBlock { Header = ["訊息", "處理"], Rows = [["伺服異常", "檢查**驅動器**。"]] },
            new ScreenBlock { Elements = [new ScreenElement { Group = "橫移", Label = "JOG+", Description = "按此鍵可**前進**。" }] });

        var quotes = new[] { "1. 按啟動鍵。", "伺服異常 | 檢查驅動器。", "1. （橫移）JOG+：按此鍵可前進。" };
        var found = SixChapterConflictChecks.Locate(manual, quotes.Select(q => Finding(q)).ToList());

        Assert.Equal(quotes, found.Select(f => f.Quote));
    }

    [Fact]
    public void Real_cross_block_quote_accepts_only_line_ending_differences()
    {
        var manual = Manual(new ParagraphBlock { Text = "先確認狀態。" }, new ParagraphBlock { Text = "再啟動設備。" });

        var found = SixChapterConflictChecks.Locate(manual, [Finding("先確認狀態。\r\n再啟動設備。")]);

        Assert.Single(found);
        Assert.Empty(SixChapterConflictChecks.Locate(manual, [Finding("先確認狀態。再啟動設備。") ]));
    }

    [Fact]
    public void Fabricated_words_numbers_missing_quotes_and_wrong_sections_remain_rejected()
    {
        var manual = Manual(new ParagraphBlock { Text = "請**帶**安全帽。使用 220V 電源。" });
        manual.Sections.Add(new RenderedSection { NodeId = 42, Title = "另一節", Blocks = [new ParagraphBlock { Text = "另一節的真實內容。" }] });
        manual.Sections.Add(new RenderedSection { NodeId = 43, Title = "清單", ModuleType = ModuleType.Bom,
            Blocks = [new ParagraphBlock { Text = "僅清單包含的料件。" }] });

        var found = SixChapterConflictChecks.Locate(manual,
        [
            Finding("請戴安全帽。"), // corrected wording is not the quoted source
            Finding("使用 380V 電源。"),
            Finding("另一節的真實內容。"),
            Finding("  "),
            Finding("僅清單包含的料件。", 43, "清單"), // BOM was not sent for review
            Finding("請帶安全帽。", null, "不存在的節"),
        ]);

        Assert.Empty(found);
    }
}
