using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Import;
using ManualStudio.Language;
using ManualStudio.Ocr;

namespace ManualStudio.Tests;

public class NavigationStripConverterTests
{
    private sealed class FakeOcr : IOcrEngine
    {
        public Task<IReadOnlyList<OcrText>> RecognizeAsync(string imagePath, CancellationToken cancellationToken = default)
        {
            var size = new FileInfo(imagePath).Length;
            string[] words = size switch { 1 => ["自动画面", "数据查看"], 2 => ["自动画面"], _ => ["SAA"] };
            IReadOnlyList<OcrText> texts = words.Select((w, i) => new OcrText(w, 0.99, new PixelBox(10 + i * 100, 10, 80, 30))).ToList();
            return Task.FromResult(texts);
        }
    }

    [Fact]
    public async Task Navigation_pictures_become_label_lines_from_the_library()
    {
        var document = new ImportedDocument();
        document.Images["strip"] = ([1], ".png");
        document.Images["auto"] = ([1, 1], ".png");
        document.Images["logo"] = ([1, 1, 1], ".png");
        var section = new ImportedSection { Level = 2, Title = "螢幕的切換" };
        section.Blocks.Add(new ParagraphBlock { Text = "HMI分為以下4大區域。" });
        section.Blocks.Add(new ImageBlock { Asset = "strip" });
        section.Blocks.Add(new ImageBlock { Asset = "logo" });
        section.Blocks.Add(new ParagraphBlock { Text = "任何時候按此鍵可回到歡迎畫面。" });
        section.Blocks.Add(new ImageBlock { Asset = "auto" });
        section.Blocks.Add(new ParagraphBlock { Text = "舊手冊的自動畫面說明。" });
        document.Sections.Add(section);

        var matcher = new LabelMatcher(
            [new LabelEntry { Id = 1, Label = "自動畫面", Description = "任何時候按此鍵可回到自動運行控制畫面。" },
             new LabelEntry { Id = 2, Label = "數據查看", Description = "任何時候按此鍵可查看運行數據。" }], []);
        var converted = await NavigationStripConverter.ConvertAsync(document, new FakeOcr(), matcher, ["SAA"]);

        Assert.Equal(1, converted);
        Assert.DoesNotContain(section.Blocks, b => b is ImageBlock);
        var lines = section.Blocks.OfType<ParagraphBlock>().Select(p => p.Text).ToList();
        Assert.Equal("HMI分為以下4大區域。", lines[0]);
        Assert.Equal("自动画面：任何時候按此鍵可回到自動運行控制畫面。", lines[1]);
        Assert.Equal("数据查看：任何時候按此鍵可查看運行數據。", lines[2]);
        Assert.Equal("任何時候按此鍵可回到歡迎畫面。", lines[3]);
        Assert.Equal(4, lines.Count);
    }
}
