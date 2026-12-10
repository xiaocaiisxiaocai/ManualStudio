using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Language;
using ManualStudio.Ocr;
using ManualStudio.Review;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))] // Paddle's native model registration must not race another real OCR fixture.
public class ReviewAndOcrTests
{
    private static readonly MachineLineage Lineage = TestData.Lineage(TestData.Machine(1, "CSZR-103C"));

    private static ScreenElement El(string label, string description, string? group = null) =>
        new() { Label = label, Description = description, Group = group };

    private static RenderedManual Manual(params RenderedSection[] sections) => new() { Sections = [.. sections] };

    private static RenderedSection Section(string title, params Block[] blocks) =>
        new() { NodeId = 1, Number = "1", Level = 1, Title = title, Blocks = [.. blocks], ModuleType = ModuleType.Text };

    private static IReadOnlyList<Issue> Check(RenderedManual manual, ProofreadOptions? options = null) =>
        Proofreader.Check(manual, Lineage, options ?? new ProofreadOptions { KnownMachineCodes = ["CSZR-103C", "ABC-9000"] });

    [Fact]
    public void Proofreader_finds_the_copy_and_edit_mistakes_of_the_sample_manual()
    {
        var issues = Check(Manual(
            Section("有關本手冊", new ParagraphBlock { Text = "本手冊主要對CSZR-1102L技能特點進行概述，並參考 ABC-9000。" }),
            Section("規格參數", new ParagraphBlock { Text = "型號：CSZR-103C，供电电源" }),
            Section("螢幕的切換", new ParagraphBlock { Text = "HMI分為以下4大區域，通過觸摸相應按鈕即可操作。" },
                new ListBlock { Items = ["一", "二", "三", "四", "五", "六"] }),
            Section("自動畫面", new ScreenBlock
            {
                Elements =
                [
                    El("單位產量", "此處顯示當前單位產量,按「清除」可使數值歸零"),
                    El("NG產量", "此處顯示當前單位產量,按「清除」可使數值歸零"),
                    El("取Tray位", "按此鍵可使伺服向取Tray位置移動"),
                    El("放Tray位", "按此鍵可使A載暫存伺服手臂向取Tray位置移動"),
                    El("置載強制滿tray", "按此鍵可強制空載平臺滿tray"),
                    El("檔板氣缸-伸", "按此鍵可使擋板氣缸縮回"),
                    El("JOG+", "按此鍵可使伺服 JOG 後退"),
                ],
            })));

        string Codes(string code) => string.Join("\n", issues.Where(i => i.Code == code).Select(i => i.Message));
        Assert.Contains("CSZR-1102L", Codes("review.model-residue"));
        Assert.Contains("ABC-9000", Codes("review.model-residue"));
        Assert.Contains("「單位產量」「NG產量」", Codes("review.duplicate-description"));
        Assert.Contains("「放Tray位」的說明提到了另一個按鍵「取Tray位」", Codes("review.other-label"));
        var opposite = Codes("review.opposite");
        Assert.Contains("「置載強制滿tray」的說明寫的是「空載」", opposite);
        Assert.Contains("「檔板氣缸-伸」的說明寫的是「縮」", opposite);
        Assert.Contains("「JOG+」的說明寫的是「後退」", opposite);
        Assert.DoesNotContain("取Tray位」的說明寫的是", opposite);
        Assert.Contains("简體字：电", Codes("review.simplified").Replace("簡", "简"));
        Assert.Contains("實際列了 6 項", Codes("review.count-mismatch"));
        Assert.DoesNotContain(issues, i => i.Message.Contains("「CSZR-103C」"));
    }

    [Fact]
    public void Proofreader_understands_chinese_counts_from_twenty_to_ninety_nine()
    {
        var matching = Check(Manual(Section("步驟", new ParagraphBlock { Text = "共有二十一項。" },
            new ListBlock { Items = Enumerable.Range(1, 21).Select(i => i.ToString()).ToList() })));
        Assert.DoesNotContain(matching, i => i.Code == "review.count-mismatch");

        var mismatching = Check(Manual(Section("步驟", new ParagraphBlock { Text = "共有九十九項。" },
            new ListBlock { Items = Enumerable.Range(1, 20).Select(i => i.ToString()).ToList() })));
        Assert.Contains(mismatching, i => i.Code == "review.count-mismatch" && i.Message.Contains("實際列了 20 項"));
    }

    [Fact]
    public void Proofreader_skips_part_lists_and_compares_ocr_with_elements()
    {
        var bom = new RenderedSection { Title = "機構件清單", ModuleType = ModuleType.Bom, Blocks = [new TableBlock { Rows = [["C-CSZR1102L01", "零件"]] }] };
        var screen = new ScreenBlock
        {
            Elements = [El("總產量", "此處顯示總產量。"), El("清除", "歸零。")],
            OcrTexts =
            [
                new OcrText("總產量", 0.99, new PixelBox(10, 10, 60, 20)),
                new OcrText("空載收tray產量", 0.95, new PixelBox(10, 40, 100, 20)),
                new OcrText("0.00mm", 0.98, new PixelBox(200, 40, 60, 20)),
                new OcrText("SAA", 1, new PixelBox(0, 0, 60, 30)),
            ],
        };

        var issues = Check(Manual(bom, Section("自動畫面", screen)), new ProofreadOptions { OcrIgnore = ["SAA"] });

        Assert.DoesNotContain(issues, i => i.Code == "review.model-residue");
        Assert.Contains(issues, i => i.Code == "review.ocr-unexplained" && i.Message.Contains("空載收tray產量") && !i.Message.Contains("SAA") && !i.Message.Contains("0.00mm"));
        Assert.Contains(issues, i => i.Code == "review.ocr-missing" && i.Message.Contains("「清除」"));
    }

    [Theory]
    [InlineData("(Mon)", true)]
    [InlineData("Thu", true)]
    [InlineData("（星期一）", true)]
    [InlineData("26/07/27 (Mon)", true)]
    [InlineData("26/07/27 (Mon）", true)]
    [InlineData("送", true)]
    [InlineData("X10", true)]
    [InlineData("XO", true)]
    [InlineData("X0", true)]
    [InlineData("0/0", true)]
    [InlineData("Y12", true)]
    [InlineData("M100", true)]
    [InlineData("JOG+", false)]
    [InlineData("X軸原點", false)]
    [InlineData("Monitor", false)]
    public void Weekdays_and_bare_plc_addresses_are_noise(string text, bool noise) =>
        Assert.Equal(noise, ScreenText.IsNoise(new OcrText(text, 0.95, new PixelBox(0, 0, 40, 20))));

    [Fact]
    public void An_english_caption_under_a_chinese_button_label_is_not_an_element()
    {
        OcrText T(string text, int x, int y) => new(text, 0.95, new PixelBox(x, y, 60, 20));
        var ocr = new[] { T("確認", 100, 100), T("ACK", 105, 124), T("ROBOT", 300, 40), T("JOG+", 100, 200), T("原點", 100, 226) };
        var matcher = new LabelMatcher([], []);

        var result = ScreenOcrMerger.Merge([], ocr, matcher, null, []);

        Assert.Equal(["ROBOT", "確認", "JOG+", "原點"], result.Candidates.Select(c => c.Label));
    }

    [Fact]
    public void A_one_character_button_with_an_english_caption_is_kept_while_lone_fragments_stay_noise()
    {
        // 上 / Up and 下 / Down buttons were dropped as one-character fragments, so 上移/下移 never located.
        OcrText T(string text, int x, int y, int width = 40) => new(text, 0.95, new PixelBox(x, y, width, 20));
        var ocr = new[] { T("上", 715, 175, 14), T("Up", 718, 193, 20), T("下", 715, 225, 14), T("Down", 712, 243, 32),
            T("送", 47, 72, 20), T("JOG+", 100, 300) };
        var matcher = new LabelMatcher([], []);

        var result = ScreenOcrMerger.Merge([new ScreenElement { Label = "上" }], ocr, matcher, null, []);

        Assert.Equal(1, result.Located);
        Assert.Equal(["下", "JOG+"], result.Candidates.Select(c => c.Label));
        Assert.Equal(["上", "下", "JOG+"], ScreenText.LabelTexts(ocr, []).Select(t => t.Text));
    }

    [Fact]
    public void Ocr_merge_locates_elements_in_reading_order_and_suggests_new_ones()
    {
        var elements = new List<ScreenElement>
        {
            El("JOG+", "左軸前進", "橫移伺服"),
            El("JOG+", "右軸前進", "升降伺服"),
            El("料號設定", "進入料號設定"),
        };
        OcrText T(string text, int x, int y, double score = 0.98) => new(text, score, new PixelBox(x, y, 50, 20));
        var ocr = new[]
        {
            T("JOG+", 525, 226), T("JOG+", 204, 226), T("料号號設定", 232, 330, 0.91),
            T("拍板關閉", 150, 238), T("積板時間", 400, 100), T("0.0S", 690, 123), T("中", 234, 238, 0.09),
            T("SAA", 4, 3), T("精板時間", 400, 300, 0.87),
        };
        var matcher = new LabelMatcher(
            [new LabelEntry { Id = 1, Label = "積板時間", Description = "此處設定積板時間（S）。", Kind = ElementKind.Input }],
            [new LabelPattern { Id = 1, Regex = @"^(.+?)關閉$", Template = "按此鍵可開啟或關閉{1}功能。", Kind = ElementKind.Toggle }]);

        var result = ScreenOcrMerger.Merge(elements, ocr, matcher, null, ["SAA"]);

        Assert.Equal(3, result.Located);
        Assert.Equal(204, result.Elements[0].Box!.Value.X);
        Assert.Equal(525, result.Elements[1].Box!.Value.X);
        Assert.Equal(232, result.Elements[2].Box!.Value.X);
        Assert.Null(elements[0].Box);

        Assert.Equal(["SAA", "積板時間", "拍板關閉", "積板時間"], result.Candidates.Select(c => c.Label));
        Assert.Equal(2, result.Candidates.Count(c => c.Label == "積板時間"));
        Assert.True(result.Candidates[0].Ignored);
        var toggle = ScreenOcrMerger.ToElement(result.Candidates[2]);
        Assert.Equal((ElementKind.Toggle, "按此鍵可開啟或關閉拍板功能。"), (toggle.Kind, toggle.Description));
        Assert.Equal(150, toggle.Box!.Value.X);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task PaddleOcr_reads_the_labels_of_a_real_hmi_screenshot()
    {
        var seed = Data.Seed.SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory)!;
        using var engine = new PaddleOcrEngine();

        var texts = await engine.RecognizeAsync(Path.Combine(seed, "assets", "cszr103c-auto.jpg"));
        var labels = texts.Where(t => !ScreenText.IsNoise(t)).Select(t => TextMatching.Normalize(t.Text)).ToHashSet();

        string[] expected = ["設備狀態", "總產量", "單位產量", "NG產量", "空載收tray產量", "放板時間", "料號選擇", "整機回原", "四軸回原點",
            "四軸夾爪解除", "橫移夾爪解除", "置載強制完tray", "空載強制滿tray", "ROBOT原點位置", "ROBOT準備就緒", "ROBOT心跳", "放板信號", "自動"];
        var found = expected.Count(e => labels.Contains(TextMatching.Normalize(e)));
        Assert.True(found >= expected.Length - 1, $"recognized {found}/{expected.Length}: {string.Join(" ", labels)}");
        Assert.All(texts, t => Assert.True(t.Box.Width > 0 && t.Box.Height > 0));
    }
}
