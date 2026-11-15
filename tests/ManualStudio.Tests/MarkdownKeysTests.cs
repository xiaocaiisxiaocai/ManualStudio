using ManualStudio.Core.Content;

namespace ManualStudio.Tests;

/// <summary>
/// The text box hides its marks, so keys must act on what the user sees: Enter goes on with a list, Backspace takes a line
/// mark away first, and the arrow keys step over hidden marks one visible character at a time.
/// </summary>
public sealed class MarkdownKeysTests
{
    [Fact]
    public void Placeholders_are_removed_whole_by_backspace_and_delete()
    {
        const string text = "本設備使用【待填：電源】電源。【待確認】";
        var afterMissing = text.IndexOf("電源。", StringComparison.Ordinal);
        Assert.Equal(("本設備使用電源。【待確認】", 5), (MarkdownKeys.Backspace(text, afterMissing)!.Value.Text, MarkdownKeys.Backspace(text, afterMissing)!.Value.Caret));
        Assert.Equal("本設備使用電源。【待確認】", MarkdownKeys.Delete(text, 5)!.Value.Text);
        Assert.Equal("本設備使用【待填：電源】電源。", MarkdownKeys.Backspace(text, text.Length)!.Value.Text);
        // Elsewhere one character as usual.
        Assert.Equal("本設備使【待填：電源】電源。【待確認】", MarkdownKeys.Backspace(text, 5)!.Value.Text);
    }

    [Fact]
    public void Typing_over_a_missing_data_marker_fills_the_data_and_keeps_the_field()
    {
        const string shown = "本設備使用【待填：電源】電源，否則可能造成危險。";

        // Only the orange marker selected and replaced.
        var exact = ManualStudio.Core.Text.MissingFieldEdit.Apply(shown, "本設備使用3相 380V電源，否則可能造成危險。");
        Assert.Equal(shown, exact.Text);
        Assert.Equal("3相 380V", exact.Filled["電源"]);

        // A few characters around it selected and typed again.
        var wider = ManualStudio.Core.Text.MissingFieldEdit.Apply(shown, "本設備使用3相 380V電源，否則可能造成危險。");
        Assert.Equal("3相 380V", wider.Filled["電源"]);

        // Other words of the same text edited too.
        var other = ManualStudio.Core.Text.MissingFieldEdit.Apply(shown, "本機器使用AC220V電源，否則可能造成嚴重危險。");
        Assert.Equal("本機器使用【待填：電源】電源，否則可能造成嚴重危險。", other.Text);
        Assert.Equal("AC220V", other.Filled["電源"]);

        // Untouched: nothing filled, the text stays.
        var untouched = ManualStudio.Core.Text.MissingFieldEdit.Apply(shown, "本設備使用【待填：電源】電源。");
        Assert.Empty(untouched.Filled);

        // Cleared or unrecognisable: refused with a hint instead of losing the field.
        Assert.Throws<InvalidOperationException>(() => ManualStudio.Core.Text.MissingFieldEdit.Apply(shown, "本設備使用電源，否則可能造成危險。"));
        Assert.Throws<InvalidOperationException>(() => ManualStudio.Core.Text.MissingFieldEdit.Apply(shown, "全部改寫了。"));

        Assert.Equal("本設備使用{電源}電源。", ManualStudio.Core.Text.MissingFieldEdit.ToFields("本設備使用【待填：電源】電源。"));
    }

    [Fact]
    public void Enter_continues_a_list_or_notice_and_ends_it_on_an_empty_item()
    {
        // At the end of an item the next item starts by itself.
        var next = MarkdownKeys.Enter("- 放入 Tray", 9)!.Value;
        Assert.Equal("- 放入 Tray\n- ", next.Text);
        Assert.Equal(next.Text.Length, next.Caret);
        // In the middle of an item the rest moves to the new item.
        Assert.Equal("- 放入\n-  Tray", MarkdownKeys.Enter("- 放入 Tray", 4)!.Value.Text);
        // Numbered lists count on.
        Assert.Equal("1. 確認氣壓\n2. ", MarkdownKeys.Enter("1. 確認氣壓", 7)!.Value.Text);
        // A notice goes on in the same notice.
        Assert.Equal("> 注意：關門\n> ", MarkdownKeys.Enter("> 注意：關門", 7)!.Value.Text);
        // Enter on an empty item takes the mark away and ends the list.
        var ended = MarkdownKeys.Enter("- 放入\n- ", 7)!.Value;
        Assert.Equal("- 放入\n", ended.Text);
        Assert.Equal(ended.Text.Length, ended.Caret);
        // Ordinary text, headings and a caret inside the mark keep the editor's own Enter.
        Assert.Null(MarkdownKeys.Enter("一般文字", 2));
        Assert.Null(MarkdownKeys.Enter("## 小標題", 6));
        Assert.Null(MarkdownKeys.Enter("- 放入", 1));
        // Windows line breaks are kept.
        Assert.Equal("- a\r\n- ", MarkdownKeys.Enter("- a", 3, "\r\n")!.Value.Text);
    }

    [Fact]
    public void Backspace_removes_a_line_mark_first_and_never_leaves_half_of_a_hidden_mark()
    {
        // At the start of an item, Backspace turns it into a paragraph.
        var plain = MarkdownKeys.Backspace("- 放入", 2)!.Value;
        Assert.Equal(("放入", 0), (plain.Text, plain.Caret));
        Assert.Equal("小標題", MarkdownKeys.Backspace("## 小標題", 3)!.Value.Text);
        Assert.Equal("注意：關門", MarkdownKeys.Backspace("> 注意：關門", 2)!.Value.Text);
        // After a bold word it deletes the last visible character of the word, and the marks stay in pairs.
        var bold = MarkdownKeys.Backspace("a**xy**b", 7)!.Value;
        Assert.Equal(("a**x**b", 4), (bold.Text, bold.Caret));
        // The only character of a bold word takes its marks with it.
        var gone = MarkdownKeys.Backspace("a**x**b", 6)!.Value;
        Assert.Equal(("ab", 1), (gone.Text, gone.Caret));
        // Right after the opening marks it deletes the character before them.
        var before = MarkdownKeys.Backspace("za**xy**b", 4)!.Value;
        Assert.Equal(("z**xy**b", 1), (before.Text, before.Caret));
        // Plain text and line breaks.
        Assert.Equal("ab", MarkdownKeys.Backspace("abc", 3)!.Value.Text);
        Assert.Equal("ab", MarkdownKeys.Backspace("a\r\nb", 3)!.Value.Text);
        Assert.Null(MarkdownKeys.Backspace("abc", 0));
    }

    [Fact]
    public void Delete_steps_over_hidden_marks_ahead_of_the_caret()
    {
        var edit = MarkdownKeys.Delete("a**xy**b", 1)!.Value;
        Assert.Equal(("a**y**b", 3), (edit.Text, edit.Caret)); // the caret stays inside the bold word
        Assert.Equal("ab", MarkdownKeys.Delete("a**x**b", 1)!.Value.Text);
        Assert.Equal("a**xy**", MarkdownKeys.Delete("a**xy**b", 7)!.Value.Text);
        Assert.Null(MarkdownKeys.Delete("abc", 3));
    }

    [Fact]
    public void Arrow_keys_move_one_visible_character_over_hidden_marks()
    {
        const string text = "a**xy**b";
        // a | x | y | b: every press moves one character that can be seen. After a bold word the caret sits inside
        // the closing marks (offset 5), so typing there goes on in bold; before it, outside (offset 1).
        var forward = new List<int> { 0 };
        for (var i = 0; i < 4; i++)
            forward.Add(MarkdownKeys.Move(text, forward[^1], 1));
        Assert.Equal([0, 1, 4, 5, 8], forward);
        var back = new List<int> { 8 };
        for (var i = 0; i < 4; i++)
            back.Add(MarkdownKeys.Move(text, back[^1], -1));
        Assert.Equal([8, 5, 4, 1, 0], back);
        // The caret never stops in front of a line's mark: typing there would break the list.
        const string list = "一\n- 二";
        Assert.Equal(4, MarkdownKeys.Move(list, 1, 1));   // end of line 1 -> after the bullet, before the text
        Assert.Equal(1, MarkdownKeys.Move(list, 4, -1));  // start of the item -> end of line 1
        // The ends do not move.
        Assert.Equal(0, MarkdownKeys.Move("ab", 0, -1));
        Assert.Equal(2, MarkdownKeys.Move("ab", 2, 1));
    }

    [Fact]
    public void A_caret_that_lands_inside_a_hidden_mark_is_moved_to_its_edge()
    {
        // The mouse or Shift+arrows can stop in the middle of **.
        Assert.Equal(1, MarkdownKeys.Snap("a**xy**b", 0, 2));  // jumped in (mouse): the middle goes to the front
        Assert.Equal(3, MarkdownKeys.Snap("a**xy**b", 1, 2));  // moving right: out the far side
        Assert.Equal(1, MarkdownKeys.Snap("a**xy**b", 3, 2));  // moving left: out the near side
        // A caret before a line's mark goes behind it (the bullet is drawn instead).
        Assert.Equal(2, MarkdownKeys.Snap("- 放入", 5, 0));
        Assert.Equal(3, MarkdownKeys.Snap("## 小標題", 8, 0));
        Assert.Equal(5, MarkdownKeys.Snap("plain", 2, 5));
    }
}
