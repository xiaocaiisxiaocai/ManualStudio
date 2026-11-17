using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Desktop.ViewModels;

namespace ManualStudio.Tests;

public sealed class AuditEditorIntegrityTests
{
    private static readonly IReadOnlyDictionary<string, string> Values = new Dictionary<string, string>
    {
        ["型號"] = "M1", ["電源"] = "380V",
    };

    private static ModuleEditorViewModel Editor(IReadOnlyList<Block> blocks,
        IReadOnlyDictionary<string, string>? values = null) =>
        new(null!, ModuleType.Text, "共用內容", blocks, null, "", displayValues: values ?? Values,
            preserveAutomaticFields: true, displayFeatures: []);

    [Theory]
    [InlineData("## ")]
    [InlineData("- ")]
    [InlineData("> 注意：")]
    public void Changing_a_shared_paragraphs_format_preserves_its_fields_and_hidden_blocks(string prefix)
    {
        var hidden = new ParagraphBlock { Text = "隱藏 {型號}", Condition = Condition.Parse("Optional") };
        var editor = Editor([new ParagraphBlock { Text = "設備 {型號} 使用 {電源}" }, hidden]);
        Assert.Single(editor.DisplayBlocks);
        Assert.IsType<TextRunBlockViewModel>(editor.Blocks[0]).Markdown = prefix + "設備 M1 使用 380V";

        var saved = editor.BuildBlocks();

        Assert.Equal("設備 {型號} 使用 {電源}", saved[0].Texts().Single());
        Assert.NotEqual(typeof(ParagraphBlock), saved[0].GetType());
        Assert.Equal(hidden.Id, saved[1].Id);
        Assert.Equal("Optional", saved[1].Condition!.ToString());
        Assert.Equal("隱藏 {型號}", saved[1].Texts().Single());
    }

    [Theory]
    [InlineData("## ")]
    [InlineData("- ")]
    public void Filling_a_missing_field_and_changing_format_keeps_the_field_and_returns_the_value(string prefix)
    {
        var editor = Editor([new ParagraphBlock { Text = "使用 {電源} 電源。" }], new Dictionary<string, string>());
        Assert.IsType<TextRunBlockViewModel>(editor.Blocks.Single()).Markdown = prefix + "使用 AC220V 電源。";

        var saved = Assert.Single(editor.BuildBlocks());

        Assert.Equal("使用 {電源} 電源。", saved.Texts().Single());
        Assert.Equal("AC220V", editor.FilledValues["電源"]);
    }

    [Fact]
    public void A_list_can_gain_an_item_without_losing_its_automatic_fields()
    {
        var editor = Editor([new ListBlock { Items = ["型號 {型號}", "電源 {電源}"] }]);
        Assert.IsType<TextRunBlockViewModel>(editor.Blocks.Single()).Markdown = "- 型號 M1\n- 已確認\n- 電源 380V";

        var list = Assert.IsType<ListBlock>(Assert.Single(editor.BuildBlocks()));

        Assert.Equal(["型號 {型號}", "已確認", "電源 {電源}"], list.Items);
    }

    [Fact]
    public void A_notice_can_split_into_a_heading_and_paragraph_then_merge_as_a_list()
    {
        var editor = Editor([new NoticeBlock { Text = "機型 {型號}。\n使用 {電源}。" }]);
        Assert.IsType<TextRunBlockViewModel>(editor.Blocks.Single()).Markdown = "## 機型 M1。\n\n使用 380V。";
        var split = editor.BuildBlocks();
        Assert.IsType<SubheadingBlock>(split[0]);
        Assert.IsType<ParagraphBlock>(split[1]);
        Assert.Equal(["機型 {型號}。", "使用 {電源}。"], split.SelectMany(block => block.Texts()));

        var merged = Editor(split);
        Assert.IsType<TextRunBlockViewModel>(merged.Blocks.Single()).Markdown = "- 機型 M1。\n- 使用 380V。";
        var list = Assert.IsType<ListBlock>(Assert.Single(merged.BuildBlocks()));
        Assert.Equal(["機型 {型號}。", "使用 {電源}。"], list.Items);
    }

    [Fact]
    public void Reordering_and_formatting_same_display_values_keeps_each_fields_identity()
    {
        var same = new Dictionary<string, string> { ["型號"] = "X", ["電源"] = "X" };
        var editor = Editor([new ParagraphBlock { Text = "型號 {型號}" }, new ParagraphBlock { Text = "電源 {電源}" }], same);
        Assert.IsType<TextRunBlockViewModel>(editor.Blocks.Single()).Markdown = "- **電源 X**\n- 型號 X";

        var list = Assert.IsType<ListBlock>(Assert.Single(editor.BuildBlocks()));

        Assert.Equal(["**電源 {電源}**", "型號 {型號}"], list.Items);
    }

    [Fact]
    public void Same_display_fields_can_be_formatted_and_split_when_their_text_anchors_are_intact()
    {
        var same = new Dictionary<string, string> { ["型號"] = "X", ["電源"] = "X" };
        var editor = Editor([new ParagraphBlock { Text = "型號 {型號}，電源 {電源}" }], same);
        Assert.IsType<TextRunBlockViewModel>(editor.Blocks.Single()).Markdown = "## 型號 **X**，\n\n電源 X";

        Assert.Equal(["型號 **{型號}**，", "電源 {電源}"], editor.BuildBlocks().SelectMany(block => block.Texts()));

        var equalParagraphs = Editor([new ParagraphBlock { Text = "{型號}" }, new ParagraphBlock { Text = "{電源}" }], same);
        Assert.IsType<TextRunBlockViewModel>(equalParagraphs.Blocks.Single()).Markdown = "## X\n\n## X";
        Assert.Equal(["{型號}", "{電源}"], equalParagraphs.BuildBlocks().SelectMany(block => block.Texts()));
    }

    [Fact]
    public void Formatting_does_not_allow_changed_values_or_ambiguous_field_moves()
    {
        var editor = Editor([new ParagraphBlock { Text = "設備 {型號} 使用 {電源}" }]);
        Assert.IsType<TextRunBlockViewModel>(editor.Blocks.Single()).Markdown = "## 設備 M2 使用 380V";
        Assert.Throws<InvalidOperationException>(() => editor.BuildBlocks());

        var ambiguous = Editor([new ParagraphBlock { Text = "第一 {型號}" }, new ParagraphBlock { Text = "第二 {電源}" }],
            new Dictionary<string, string> { ["型號"] = "X", ["電源"] = "X" });
        Assert.IsType<TextRunBlockViewModel>(ambiguous.Blocks.Single()).Markdown = "## 乙 X\n\n甲 X";
        Assert.Throws<InvalidOperationException>(() => ambiguous.BuildBlocks());
    }

    [Theory]
    [InlineData("0.5 MPa 為額定氣壓")]
    [InlineData("12.75 mm")]
    public void Decimal_technical_text_stays_text_during_parse_and_enter(string text)
    {
        Assert.Equal(text, Assert.IsType<ParagraphBlock>(Assert.Single(BlockMarkdown.Parse(text))).Text);
        Assert.Null(MarkdownKeys.Enter(text, text.Length));
    }

    [Fact]
    public void Inserting_a_paragraph_does_not_reparse_an_unchanged_decimal_as_a_numbered_item()
    {
        var editor = Editor([new ParagraphBlock { Text = "0.5 MPa 為額定氣壓" }, new ParagraphBlock { Text = "型號 {型號}" }]);
        var run = Assert.IsType<TextRunBlockViewModel>(editor.Blocks.Single());
        run.Markdown = "新增說明\n\n" + run.Markdown;

        var saved = editor.BuildBlocks();

        Assert.All(saved, block => Assert.IsType<ParagraphBlock>(block));
        Assert.Equal(["新增說明", "0.5 MPa 為額定氣壓", "型號 {型號}"], saved.SelectMany(block => block.Texts()));
    }

    [Theory]
    [InlineData("1. 步驟", "2. ")]
    [InlineData("1、步驟", "2、 ")]
    [InlineData("1)步驟", "2) ")]
    public void Actual_numbered_items_still_parse_and_continue(string text, string next)
    {
        var list = Assert.IsType<ListBlock>(Assert.Single(BlockMarkdown.Parse(text)));
        Assert.True(list.Ordered);
        Assert.Equal("步驟", Assert.Single(list.Items));
        Assert.Equal(text + "\n" + next, MarkdownKeys.Enter(text, text.Length)!.Value.Text);
    }
}
