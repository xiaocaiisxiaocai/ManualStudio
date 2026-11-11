using ManualStudio.Core.Content;
using ManualStudio.Core.Model;

namespace ManualStudio.Tests;

/// <summary>A section's text is edited as one box of simple Markdown and stored as the same blocks as before.</summary>
public sealed class BlockMarkdownTests
{
    [Fact]
    public void Text_blocks_round_trip_through_one_text_box()
    {
        List<Block> blocks =
        [
            new ParagraphBlock { Text = "本機由上料、輸送與下料三段組成。\n第二行仍屬同一段。" },
            new SubheadingBlock { Text = "上料段" },
            new ListBlock { Items = ["放入 Tray", "按「啟動」"] },
            new ListBlock { Ordered = true, Items = ["確認氣壓", "開機"] },
            new NoticeBlock { Level = NoticeLevel.Warning, Text = "作業前確認安全門已關閉。\n不可伸手進入。" },
            new ParagraphBlock { Text = "**粗體**與 {型號} 照舊。" },
        ];

        var markdown = BlockMarkdown.ToMarkdown(blocks);
        var parsed = BlockMarkdown.Parse(markdown);

        Assert.Equal(blocks.Select(b => b.GetType()), parsed.Select(b => b.GetType()));
        Assert.Equal("本機由上料、輸送與下料三段組成。\n第二行仍屬同一段。", ((ParagraphBlock)parsed[0]).Text);
        Assert.Equal("上料段", ((SubheadingBlock)parsed[1]).Text);
        Assert.Equal(["放入 Tray", "按「啟動」"], ((ListBlock)parsed[2]).Items);
        Assert.True(((ListBlock)parsed[3]).Ordered);
        var notice = (NoticeBlock)parsed[4];
        Assert.Equal(NoticeLevel.Warning, notice.Level);
        Assert.Equal("作業前確認安全門已關閉。\n不可伸手進入。", notice.Text);
        Assert.Equal("**粗體**與 {型號} 照舊。", ((ParagraphBlock)parsed[5]).Text);
        Assert.Equal(markdown, BlockMarkdown.ToMarkdown(parsed));
    }

    [Fact]
    public void An_empty_line_starts_a_new_paragraph_and_plain_lines_stay_together()
    {
        var parsed = BlockMarkdown.Parse("第一段第一行\r\n第一段第二行\r\n\r\n\r\n第二段");
        Assert.Equal(["第一段第一行\n第一段第二行", "第二段"], parsed.OfType<ParagraphBlock>().Select(p => p.Text));
        Assert.Empty(BlockMarkdown.Parse("  \n\n"));
        var notice = Assert.IsType<NoticeBlock>(Assert.Single(BlockMarkdown.Parse("> 小心夾手")));
        Assert.Equal(NoticeLevel.Caution, notice.Level);
    }

    [Fact]
    public void Buttons_toggle_marks_on_the_selected_lines()
    {
        var bold = MarkdownEditing.Bold("按啟動鍵", 1, 3);
        Assert.Equal("按**啟動**鍵", bold.Text);
        Assert.Equal("按啟動鍵", MarkdownEditing.Bold(bold.Text, bold.SelectionStart, bold.SelectionEnd).Text);

        Assert.Equal("第一段\n## 上料段\n其他", MarkdownEditing.Heading("第一段\n上料段\n其他", 5, 5).Text);
        var list = MarkdownEditing.List("放入 Tray\n按啟動", 0, 9);
        Assert.Equal("- 放入 Tray\n- 按啟動", list.Text);
        Assert.Equal("放入 Tray\n按啟動", MarkdownEditing.List(list.Text, list.SelectionStart, list.SelectionEnd).Text);
        Assert.Equal("> 注意：關閉安全門", MarkdownEditing.Notice("關閉安全門", 0, 0).Text);
    }
}
