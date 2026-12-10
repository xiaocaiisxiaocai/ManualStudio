using ManualStudio.Core.Model;
using ManualStudio.Language;

namespace ManualStudio.Tests;

public class LanguageTests
{
    [Theory]
    [InlineData("屏幕的切换", "螢幕的切換")]
    [InlineData("人机接口操作说明", "人機介面操作說明")]
    [InlineData("设备必须按照规格参数", "設備必須按照規格參數")]
    [InlineData("使用触摸屏操作注意事项", "使用觸控螢幕操作注意事項")]
    [InlineData("驱动系统的带轮、丝杆", "驅動系統的皮帶輪、螺桿")]
    [InlineData("驱动系统的皮带轮", "驅動系統的皮帶輪")]
    [InlineData("信号灯亮", "訊號燈亮")]
    [InlineData("按「启动」键，屏幕亮", "按「启动」鍵，螢幕亮")]
    [InlineData("說明「设置」与接口", "說明「设置」與介面")]
    public void ToTaiwan_uses_character_conversion_and_manual_terms(string simplified, string expected) =>
        Assert.Equal(expected, ChineseConverter.Shared.ToTaiwan(simplified));

    [Fact]
    public void ToTraditional_keeps_wording()
    {
        Assert.Equal("人機接口", ChineseConverter.Shared.ToTraditional("人机接口"));
        Assert.Equal("「设备」狀態", ChineseConverter.Shared.ToTraditional("「设备」状态"));
        Assert.Equal(["备", "状"], ChineseConverter.Shared.SimplifiedCharacters("設备状態").Select(c => c.ToString()));
        Assert.Empty(ChineseConverter.Shared.SimplifiedCharacters("避免訊號干擾"));
        Assert.Empty(ChineseConverter.Shared.SimplifiedCharacters("按「启动」鍵"));
    }

    [Theory]
    [InlineData("料号號設定", "料號設定", true)]
    [InlineData("精板時間", "積板時間", true)]
    [InlineData("JOG+", "JOG-", false)]
    [InlineData("置載完ray數量", "置載完tray數量", false)]
    [InlineData("上頁", "下頁", false)]
    public void Ocr_slips_are_recognized_without_confusing_symbols(string a, string b, bool expected) =>
        Assert.Equal(expected, TextMatching.IsLikelySameLabel(TextMatching.Normalize(a), TextMatching.Normalize(b)));

    [Fact]
    public void Normalize_folds_width_case_spaces_and_cjk_hyphens()
    {
        Assert.Equal("jog+", TextMatching.Normalize("ＪＯＧ＋"));
        Assert.Equal("檔板氣缸伸", TextMatching.Normalize("檔板氣缸 - 伸"));
        Assert.Equal("台車扣鎖扣", TextMatching.Normalize("臺車扣鎖-扣"));
        // Look-alikes OCR confuses on HMI screens (measured on the users' old manuals).
        Assert.Equal(TextMatching.Normalize("總產量"), TextMatching.Normalize("總産量"));
        Assert.Equal("第一軸", TextMatching.Normalize("第—軸"));
        Assert.Equal(TextMatching.Normalize("I/O監控"), TextMatching.Normalize("I/0監控"));
        Assert.Equal(TextMatching.Normalize("下料OK"), TextMatching.Normalize("下料0K"));
        // Values keep their digits so they are still recognised as values.
        Assert.Equal("0mm", TextMatching.Normalize("0mm"));
        Assert.Equal("0/0", TextMatching.Normalize("0/0"));
        Assert.Equal("1/0", TextMatching.Normalize("1/0"));
        Assert.Equal("y100", TextMatching.Normalize("Y100"));
        Assert.Equal("0.5mpa", TextMatching.Normalize("0.5MPa"));
        Assert.Equal("10kg", TextMatching.Normalize("10kg"));
        Assert.True(TextMatching.BigramSimilarity("基本安全知識", "1.1 基本安全知識") > 0.7);
        Assert.True(TextMatching.BigramSimilarity("基本安全知識", "維護與保養") < 0.1);
    }

    private static LabelMatcher Matcher(params LabelEntry[] entries) => new(entries,
    [
        new LabelPattern { Id = 1, Regex = @"^JOG\+$", Template = "按此鍵可使{group|伺服} JOG 前進。", Priority = 10 },
        new LabelPattern { Id = 2, Regex = @"^(.+?)關閉$", Template = "按此鍵可開啟或關閉{1}功能。", Kind = ElementKind.Toggle, Priority = 20 },
        new LabelPattern { Id = 3, Regex = @"^(.+?)[-－]?伸$", Template = "按此鍵可使{1}伸出。", Priority = 30 },
        new LabelPattern { Id = 4, Regex = "[", Template = "invalid regex is ignored" },
    ]);

    [Fact]
    public void Suggest_prefers_most_specific_library_entry_then_fuzzy_then_pattern()
    {
        var machine = TestData.Machine(7, "CSZR-103C");
        var lineage = TestData.Lineage(machine);
        var matcher = Matcher(
            new LabelEntry { Id = 1, Label = "積板時間", Description = "此處設定積板時間（S）。", Kind = ElementKind.Input },
            new LabelEntry { Id = 2, Label = "原點複歸", Aliases = ["原點復歸"], Description = "按此鍵可使{group|伺服}原點復歸。" },
            new LabelEntry { Id = 3, Label = "原點複歸", Description = "本機型專用說明。", Scope = ModuleScope.Machine, MachineId = 7 },
            new LabelEntry { Id = 4, Label = "原點複歸", Description = "別的機型。", Scope = ModuleScope.Machine, MachineId = 99 });

        Assert.Equal("本機型專用說明。", matcher.Suggest("原點複歸", "橫移伺服", lineage)!.Description);
        var alias = matcher.Suggest("原點復歸", "橫移伺服")!;
        Assert.Equal(LabelSource.Library, alias.Source);
        Assert.Equal("按此鍵可使橫移伺服原點復歸。", alias.Description);
        Assert.Equal("按此鍵可使伺服原點復歸。", matcher.Suggest("原點復歸")!.Description);

        var fuzzy = matcher.Suggest("精板時間")!;
        Assert.Equal(LabelSource.LibraryFuzzy, fuzzy.Source);
        Assert.Equal(ElementKind.Input, fuzzy.Kind);

        var toggle = matcher.Suggest("讀碼關閉")!;
        Assert.Equal((LabelSource.Pattern, "按此鍵可開啟或關閉讀碼功能。", ElementKind.Toggle), (toggle.Source, toggle.Description, toggle.Kind));
        Assert.Equal("按此鍵可使牙叉伸出。", matcher.Suggest("牙叉-伸")!.Description);
        Assert.Equal("按此鍵可使空載伺服左 JOG 前進。", matcher.Suggest("JOG+", "空載伺服左")!.Description);
        Assert.Null(matcher.Suggest("完全沒見過"));
    }

    [Fact]
    public void Generalize_replaces_the_group_name()
    {
        Assert.Equal("按此鍵可使{group} JOG 前進。", LabelMatcher.Generalize("按此鍵可使橫移伺服 JOG 前進。", "橫移伺服"));
        Assert.Equal("固定說明", LabelMatcher.Generalize("固定說明", null));
    }
}
