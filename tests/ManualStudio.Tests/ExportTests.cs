using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using SkiaSharp;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Export;

namespace ManualStudio.Tests;

public sealed class ExportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ms-export-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void A_tiny_image_with_callouts_is_written_instead_of_crashing()
    {
        var source = Path.Combine(_dir, "tiny.png");
        using (var bitmap = new SKBitmap(10, 10))
        using (var image = SKImage.FromBitmap(bitmap))
        using (var data = image.Encode(SKEncodedImageFormat.Png, 100))
        using (var stream = File.Create(source))
            data.SaveTo(stream);
        var output = Path.Combine(_dir, "tiny-callout.png");

        CalloutRenderer.Render(source, [(1, new PixelBox(0, 0, 5, 5))], output);

        Assert.True(new FileInfo(output).Length > 0);
    }

    // 2x1 transparent PNG.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAC0lEQVR42mNgQAcAAAkAAX8vBzIAAAAASUVORK5CYII=");

    private RenderedManual SampleManual() => new()
    {
        Title = "CSZR-103C 操作說明書",
        ManualNo = "SAA-103C-001",
        Version = "1.0",
        MachineCode = "CSZR-103C",
        MachineName = "TRAY式雙工位收放板機",
        Date = new DateTime(2026, 10, 31),
        Sections =
        [
            new RenderedSection { Number = null, Level = 1, Title = "有關本手冊", Blocks = [new ParagraphBlock { Text = "第一行\n第二行 **粗體** 【待填：電源】" }] },
            new RenderedSection
            {
                Number = "1", Level = 1, Title = "安全與預防",
                Children =
                [
                    new RenderedSection
                    {
                        Number = "1.1", Level = 2, Title = "基本安全知識",
                        Blocks =
                        [
                            new SubheadingBlock { Text = "正確使用方法" },
                            new ListBlock { Items = ["遵守手冊", "定期檢查"] },
                            new ListBlock { Ordered = true, Items = ["一", "二"] },
                            new ListBlock { Ordered = true, Items = ["重新從 1 開始"] },
                            new NoticeBlock { Level = NoticeLevel.Danger, Text = "本設備使用 AC220V 電源。\n【待確認】第二行" },
                            new TableBlock { Header = ["項目", "週期"], Rows = [["清潔", "每天"], ["潤滑"]], ColumnWeights = [30] },
                        ],
                    },
                ],
            },
            new RenderedSection
            {
                Number = "2", Level = 1, Title = "人機介面",
                Blocks =
                [
                    new ImageBlock { Asset = "dot.png", Caption = "示意圖", WidthPercent = 50 },
                    new ImageBlock { Asset = "missing.png" },
                    new ScreenBlock
                    {
                        Asset = "dot.png",
                        Elements =
                        [
                            new ScreenElement { Group = "橫移伺服", Label = "JOG+", Description = "前進" },
                            new ScreenElement { Group = "橫移伺服", Label = "JOG-", Description = "後退" },
                            new ScreenElement { Group = "升降伺服", Label = "原點", Description = "回原點" },
                        ],
                    },
                ],
            },
        ],
    };

    [Theory]
    [InlineData("zh-TW", "草稿・未正式發行")]
    [InlineData("th", "ฉบับร่าง – ยังไม่เผยแพร่อย่างเป็นทางการ")]
    public void Drafts_are_marked_on_the_cover_and_every_page_header(string language, string mark)
    {
        File.WriteAllBytes(Path.Combine(_dir, "dot.png"), Png);
        var draft = Path.Combine(_dir, "draft.docx");
        var formal = Path.Combine(_dir, "formal.docx");

        DocxExporter.Export(SampleManual(), draft, new ExportOptions { Language = language, Draft = true, ResolveAsset = name => Path.Combine(_dir, name) });
        DocxExporter.Export(SampleManual(), formal, new ExportOptions { Language = language, ResolveAsset = name => Path.Combine(_dir, name) });

        using (var document = WordprocessingDocument.Open(draft, false))
        {
            Assert.Empty(new OpenXmlValidator().Validate(document));
            var main = document.MainDocumentPart!;
            Assert.StartsWith(mark + "　CSZR-103C 操作說明書", main.HeaderParts.Single().Header!.InnerText);
            var cover = main.Document!.Body!.Elements<Paragraph>().Take(6).Select(p => p.InnerText).ToList();
            Assert.Contains(mark, cover);
            Assert.Contains(main.Document.Body.Descendants<Color>(), c => c.Val?.Value == "C00000");
        }
        using (var document = WordprocessingDocument.Open(formal, false))
        {
            Assert.Equal("CSZR-103C 操作說明書", document.MainDocumentPart!.HeaderParts.Single().Header!.InnerText);
            Assert.DoesNotContain(mark, document.MainDocumentPart.Document!.Body!.InnerText);
        }
    }

    [Theory]
    [InlineData("zh-TW")]
    [InlineData("en")]
    [InlineData("th")]
    [InlineData("vi")]
    public void Export_produces_a_schema_valid_document(string language)
    {
        File.WriteAllBytes(Path.Combine(_dir, "dot.png"), Png);
        var output = Path.Combine(_dir, $"manual-{language}.docx");

        DocxExporter.Export(SampleManual(), output, new ExportOptions
        {
            Language = language,
            ResolveAsset = name => Path.Combine(_dir, name),
            CoverLogoPath = Path.Combine(_dir, "dot.png"),
        });

        using var document = WordprocessingDocument.Open(output, false);
        var errors = new OpenXmlValidator().Validate(document)
            .Select(e => $"{e.Path?.XPath}: {e.Description}")
            .ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));

        var main = document.MainDocumentPart!;
        var text = main.Document!.Body!.InnerText;
        Assert.Contains("1.1 基本安全知識", text);
        Assert.Contains("【圖片遺失：missing.png】", text);
        Assert.Single(main.ImageParts);
        Assert.NotNull(main.HeaderParts.Single().Header);

        var headings = main.Document.Body.Descendants<ParagraphStyleId>().Select(s => s.Val!.Value).ToList();
        Assert.Contains("Heading1", headings);
        Assert.Contains("Heading2", headings);
        // One bullet instance plus one per ordered list.
        Assert.Equal(3, main.NumberingDefinitionsPart!.Numbering!.Elements<NumberingInstance>().Count());
        Assert.Contains(main.Document.Body.Descendants<Highlight>(), h => h.Val?.Value == HighlightColorValues.Yellow);
    }

    [Fact]
    public void Template_styles_are_reused_and_missing_styles_added()
    {
        var templatePath = Path.Combine(_dir, "template.docx");
        using (var template = WordprocessingDocument.Create(templatePath, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = template.AddMainDocumentPart();
            main.Document = new Document(new Body());
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(new Style(
                new StyleName { Val = "heading 1" },
                new StyleRunProperties(new Color { Val = "FF0000" }))
            { Type = StyleValues.Paragraph, StyleId = "Heading1" });
        }

        var output = Path.Combine(_dir, "templated.docx");
        DocxExporter.Export(SampleManual(), output, new ExportOptions { TemplatePath = templatePath });

        using var document = WordprocessingDocument.Open(output, false);
        var styles = document.MainDocumentPart!.StyleDefinitionsPart!.Styles!.Elements<Style>().ToList();
        var heading = Assert.Single(styles, s => s.StyleId == "Heading1");
        Assert.Equal("FF0000", heading.Descendants<Color>().Single().Val!.Value);
        Assert.Contains(styles, s => s.StyleId == "TableText");
    }

    [Fact]
    public void ImageInfo_reads_png_and_jpeg_sizes()
    {
        Assert.Equal((2, 1), ImageInfo.TryRead(Png));
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x01, 0xE0, 0x03, 0x20, 0x03, 0x01];
        Assert.Equal((800, 480), ImageInfo.TryRead(jpeg));
        Assert.Null(ImageInfo.TryRead([1, 2, 3]));
    }

    [Fact]
    public void Failed_export_keeps_the_existing_document_and_removes_the_temporary_file()
    {
        var output = Path.Combine(_dir, "protected.docx");
        var original = System.Text.Encoding.UTF8.GetBytes("existing document");
        File.WriteAllBytes(output, original);

        Assert.Throws<InvalidOperationException>(() => DocxExporter.Export(SampleManual(), output,
            new ExportOptions { ResolveAsset = _ => throw new InvalidOperationException("asset failure") }));

        Assert.Equal(original, File.ReadAllBytes(output));
        Assert.Empty(Directory.GetFiles(_dir, ".protected.docx.*.tmp"));
    }

    [Fact]
    public void Successful_export_atomically_replaces_an_existing_document()
    {
        var output = Path.Combine(_dir, "replace.docx");
        File.WriteAllText(output, "old");
        File.WriteAllBytes(Path.Combine(_dir, "dot.png"), Png);

        DocxExporter.Export(SampleManual(), output, new ExportOptions { ResolveAsset = name => Path.Combine(_dir, name) });

        using var document = WordprocessingDocument.Open(output, false);
        Assert.Empty(new OpenXmlValidator().Validate(document));
        Assert.Empty(Directory.GetFiles(_dir, ".replace.docx.*.tmp"));
    }
}
