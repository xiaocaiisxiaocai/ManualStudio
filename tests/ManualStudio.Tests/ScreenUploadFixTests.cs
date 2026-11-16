using ManualStudio.Core.Content;
using ManualStudio.Import;
using ManualStudio.Language;

namespace ManualStudio.Tests;

public class ScreenUploadFixTests
{
    private static OcrText Text(string text, int x, int y, int w = 80, int h = 24, double score = 0.9) =>
        new(text, score, new PixelBox(x, y, w, h));

    [Fact]
    public void A_two_line_button_gets_its_on_off_word_back()
    {
        var joined = ScreenText.LabelTexts([
            Text("掉板检知", 100, 100), Text("關閉", 105, 126, 60),
            Text("取抖動", 300, 100), Text("蘭閉", 305, 126, 60, 24, 0.56),
            Text("輸送掃碼", 500, 100), Text("關", 520, 126, 30),
            Text("拍板關閉", 700, 100),
        ], []);

        Assert.Equal(["掉板检知關閉", "取抖動蘭閉", "輸送掃碼關", "拍板關閉"], joined.Select(t => t.Text));
    }

    [Fact]
    public void A_name_on_its_own_line_is_not_joined_to_a_button_in_another_column()
    {
        var kept = ScreenText.LabelTexts([Text("確認", 100, 100), Text("關閉", 400, 126, 60)], []);
        Assert.Equal(["確認", "關閉"], kept.Select(t => t.Text));
    }

    [Theory]
    [InlineData("掉板检知關閉", "掉板檢知關閉", true)]
    [InlineData("参数画面", "參數畫面", true)]
    [InlineData("拍板關閉", "拍板開啟", false)]
    public void Simplified_print_matches_the_traditional_label(string printed, string label, bool same) =>
        Assert.Equal(same, ScreenText.SameLabel(printed, label));

    [Fact]
    public void A_company_name_with_one_ocr_slip_is_still_ignored() =>
        Assert.True(ScreenText.IsIgnored("Symtek Autumation Asia", ["Symtek Automation Asia"]));

    [Fact]
    public void Several_name_and_description_lines_in_one_paragraph_are_separate_buttons()
    {
        var document = StructureBuilder.Build(
        [
            new DocParagraph("3 人機介面操作說明", 1),
            new DocParagraph("3.8 參數畫面一", 2),
            new DocImage([1, 2, 3], ".png"),
            new DocParagraph("掉板檢知關閉：按此鍵可開啟/關閉掉板檢知功能\n取板抖動關閉：按此鍵可開啟/關閉取板抖動功能"),
            new DocParagraph("片數完板關閉：按此鍵可開啟/關閉片數完板功能"),
            new DocParagraph("厚度偵測關閉：按此鍵可開啟/關閉厚度偵測功能\v光電完板開啟：按此鍵可開啟/關閉光電完板功能"),
        ], "t.doc");

        var screen = document.AllSections().Single(s => s.Title.Contains("參數畫面一")).Blocks.OfType<ScreenBlock>().Single();
        Assert.Equal(["掉板檢知關閉", "取板抖動關閉", "片數完板關閉", "厚度偵測關閉", "光電完板開啟"], screen.Elements.Select(e => e.Label));
        Assert.All(screen.Elements, e => Assert.NotEmpty(e.Description));
    }
}
