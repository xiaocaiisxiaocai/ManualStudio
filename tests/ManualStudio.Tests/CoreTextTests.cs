using ManualStudio.Core.Content;
using ManualStudio.Core.Json;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;

namespace ManualStudio.Tests;

public class CoreTextTests
{
    [Theory]
    [InlineData("按此鍵可清除。【待確認】", "按此鍵可清除。")]
    [InlineData("【待確認】按此鍵可清除。", "按此鍵可清除。")]
    [InlineData("按此鍵可清除。【待確認：缺少 PLC 註解】【待確認】", "按此鍵可清除。")]
    [InlineData("按此鍵可清除。", "按此鍵可清除。")]
    public void Confirming_removes_every_pending_mark(string text, string confirmed) =>
        Assert.Equal(confirmed, InlineText.RemovePendingMarkers(text));

    [Fact]
    public void Missing_data_and_pending_text_are_cut_out_to_be_marked_in_the_preview()
    {
        var parts = ManualStudio.Desktop.Views.MarkedText.Split("本設備使用【待填：電源】電源。規格【待確認：電壓】【待確認】");

        Assert.Equal(["本設備使用", "【待填：電源】", "電源。規格", "【待確認：電壓】", "【待確認】"], parts.Select(p => p.Text));
        Assert.Equal([null, ManualStudio.Desktop.Views.MarkedText.Kind.Missing, null,
            ManualStudio.Desktop.Views.MarkedText.Kind.Pending, ManualStudio.Desktop.Views.MarkedText.Kind.Pending], parts.Select(p => p.Marker));
    }

    [Fact]
    public void Condition_parses_required_any_and_excluded_tokens()
    {
        var condition = Condition.Parse("Robot ?讀碼,?除靜電 -手動版")!;

        Assert.Equal(["Robot"], condition.AllOf);
        Assert.Equal(["讀碼", "除靜電"], condition.AnyOf);
        Assert.Equal(["手動版"], condition.NoneOf);
        Assert.Equal("Robot ?讀碼 ?除靜電 -手動版", condition.ToString());
        Assert.Null(Condition.Parse("  "));
    }

    [Theory]
    [InlineData(new[] { "Robot", "讀碼" }, true)]
    [InlineData(new[] { "robot", "除靜電" }, true)]
    [InlineData(new[] { "讀碼" }, false)]
    [InlineData(new[] { "Robot" }, false)]
    [InlineData(new[] { "Robot", "讀碼", "手動版" }, false)]
    public void Condition_evaluates_against_features(string[] features, bool expected)
    {
        var condition = Condition.Parse("Robot ?讀碼 ?除靜電 -手動版")!;
        Assert.Equal(expected, condition.IsSatisfiedBy(features));
    }

    [Fact]
    public void Resolve_substitutes_known_variables_and_marks_missing_ones()
    {
        var missing = new List<string>();
        var values = new Dictionary<string, string> { ["型號"] = "CSZR-103C" };

        var text = InlineText.Resolve("型號：{型號}，電源：{電源}，再次 {電源}", k => values.GetValueOrDefault(k), missing);

        Assert.Equal("型號：CSZR-103C，電源：【待填：電源】，再次 【待填：電源】", text);
        Assert.Equal(["電源"], missing);
        Assert.True(InlineText.HasMissingMarker(text));
    }

    [Fact]
    public void Parse_splits_bold_runs_and_keeps_unmatched_markers()
    {
        var runs = InlineText.Parse("按下**啟動**按鈕 **未閉合");

        Assert.Equal(
            [new InlineRun("按下", false), new InlineRun("啟動", true), new InlineRun("按鈕 **未閉合", false)],
            runs);
        Assert.Equal("按下啟動按鈕 **未閉合", InlineText.StripMarkup("按下**啟動**按鈕 **未閉合"));
    }

    [Fact]
    public void Blocks_round_trip_through_json_with_type_discriminator()
    {
        List<Block> blocks =
        [
            new ParagraphBlock { Text = "本機型為 {型號}", Condition = Condition.Parse("Robot") },
            new TableBlock { Header = ["項目", "週期"], Rows = [["清潔", "每天"]] },
            new ScreenBlock { Asset = "auto.jpg", Elements = [new ScreenElement { Label = "JOG+", Kind = ElementKind.Button, Description = "前進" }] },
            new NoticeBlock { Level = NoticeLevel.Warning, Text = "注意安全" },
        ];

        var json = ManualJson.Serialize(blocks);
        var back = ManualJson.Deserialize<List<Block>>(json);

        Assert.Contains("\"type\":\"screen\"", json);
        Assert.Contains("本機型為", json);
        Assert.IsType<ParagraphBlock>(back[0]);
        Assert.Equal(["Robot"], back[0].Condition!.AllOf);
        Assert.Equal("清潔", ((TableBlock)back[1]).Rows[0][0]);
        Assert.Equal("JOG+", ((ScreenBlock)back[2]).Elements[0].Label);
        Assert.Equal(NoticeLevel.Warning, ((NoticeBlock)back[3]).Level);
        Assert.Equal(blocks[0].Id, back[0].Id);
    }

    [Fact]
    public void Lineage_variables_prefer_the_nearest_machine()
    {
        var root = TestData.Machine(1, "BASE");
        root.Variables["電源"] = "AC220V";
        root.Variables["氣壓"] = "0.5 MPa";
        var derived = TestData.Machine(2, "NEW");
        derived.BaseMachineId = 1;
        derived.Variables["電源"] = "3相 380V";

        var lineage = MachineLineage.Build(derived, id => id == 1 ? root : null);

        Assert.Equal("3相 380V", lineage.Variable("電源"));
        Assert.Equal("0.5 MPa", lineage.Variable("氣壓"));
        Assert.Equal(1, lineage.Depth(1));
    }
}
