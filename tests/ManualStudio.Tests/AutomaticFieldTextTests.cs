using ManualStudio.Desktop.Services;

namespace ManualStudio.Tests;

public sealed class AutomaticFieldTextTests
{
    [Fact]
    public void Text_without_fields_is_saved_as_edited()
    {
        Assert.Equal("修改后的普通文字", AutomaticFieldText.Restore("普通文字", "修改后的普通文字",
            new Dictionary<string, string>()));
    }

    [Fact]
    public void Ordinary_text_can_be_inserted_deleted_and_reworded_around_fields()
    {
        var values = new Dictionary<string, string> { ["型號"] = "CSU-713B", ["電源"] = "AC380V" };
        var restored = AutomaticFieldText.Restore("設備 {型號} 使用 {電源}。",
            "本機 CSU-713B，改為使用 AC380V 供電。", values);

        Assert.Equal("本機 {型號}，改為使用 {電源} 供電。", restored);
    }

    [Theory]
    [InlineData("設備 CSU-713C 使用 AC380V。")]
    [InlineData("設備使用 AC380V。")]
    [InlineData("設備 CSU-713B 使用 AC220V。")]
    public void Changed_or_deleted_field_values_are_rejected(string edited)
    {
        var values = new Dictionary<string, string> { ["型號"] = "CSU-713B", ["電源"] = "AC380V" };

        Assert.Throws<InvalidOperationException>(() =>
            AutomaticFieldText.Restore("設備 {型號} 使用 {電源}。", edited, values));
    }

    [Fact]
    public void Adjacent_fields_with_the_same_display_value_keep_their_own_tokens()
    {
        var values = new Dictionary<string, string> { ["型號"] = "X", ["電源"] = "X" };

        var restored = AutomaticFieldText.Restore("{型號}{電源}", "前XX後", values);

        Assert.Equal("前{型號}{電源}後", restored);
    }

    [Fact]
    public void Literal_text_equal_to_a_field_value_is_not_globally_replaced()
    {
        var values = new Dictionary<string, string> { ["型號"] = "X" };

        var restored = AutomaticFieldText.Restore("X-{型號}-X", "前X-X-X後", values);

        Assert.Equal("前X-{型號}-X後", restored);
    }

    [Fact]
    public void Repeated_field_occurrences_preserve_order_and_identity()
    {
        var values = new Dictionary<string, string> { ["型號"] = "M1", ["電源"] = "M1" };

        var restored = AutomaticFieldText.Restore("一{型號}二{電源}三{型號}",
            "开始一M1，二M1，三M1结束", values);

        Assert.Equal("开始一{型號}，二{電源}，三{型號}结束", restored);
    }

    [Fact]
    public void Unknown_fields_use_and_preserve_the_visible_missing_marker()
    {
        var restored = AutomaticFieldText.Restore("電源：{電源}。", "额定電源：【待填：電源】，请填写。",
            new Dictionary<string, string>());

        Assert.Equal("额定電源：{電源}，请填写。", restored);
        Assert.Throws<InvalidOperationException>(() => AutomaticFieldText.Restore("電源：{電源}。",
            "额定電源：AC220V。", new Dictionary<string, string>()));
    }

    [Fact]
    public void Equally_good_positions_are_rejected_instead_of_guessed()
    {
        var values = new Dictionary<string, string> { ["型號"] = "Z" };

        Assert.Throws<InvalidOperationException>(() =>
            AutomaticFieldText.Restore("L{型號}R", "LZZR", values));
    }

    [Fact]
    public void Large_text_with_a_small_literal_edit_stays_bounded_and_preserves_the_field()
    {
        var source = new string('甲', 5_000) + "{型號}" + new string('乙', 5_000);
        var edited = "前" + new string('甲', 5_000) + "M1" + new string('乙', 5_000);

        var restored = AutomaticFieldText.Restore(source, edited,
            new Dictionary<string, string> { ["型號"] = "M1" });

        Assert.Equal("前" + new string('甲', 5_000) + "{型號}" + new string('乙', 5_000), restored);
    }

    [Fact]
    public void Protected_text_over_the_safety_limit_is_rejected()
    {
        var source = new string('甲', 33_000) + "{型號}";
        var edited = new string('乙', 33_000) + "M1";

        Assert.Throws<InvalidOperationException>(() => AutomaticFieldText.Restore(source, edited,
            new Dictionary<string, string> { ["型號"] = "M1" }));
    }
}
