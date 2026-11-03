using System.Security.Cryptography;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ManualStudio.Core.Model;
using ManualStudio.Import.Automation;
using Xunit;

namespace ManualStudio.Tests;

internal static class RealExplanationFile
{
    public const string Name = "人機解释.docx";
    public const string Hash = "B817F1869BE867D368B01706FC35B23E223C458496D833577EDE8E88BB4B2B2E";
    public static string Path() => System.IO.Path.Combine(RealManualFiles.DirectoryPath(), Name);
}

public sealed class RealExplanationFactAttribute : FactAttribute
{
    public RealExplanationFactAttribute()
    {
        var directory = RealManualFiles.DirectoryPath();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)
            || !File.Exists(System.IO.Path.Combine(directory, RealExplanationFile.Name)))
            Skip = "未设置 MANUALSTUDIO_REAL_MANUALS，或目录中缺少人機解释.docx。";
    }
}

public sealed class ExplanationParserTests
{
    private static LocatedDocument Doc(params LocatedBlock[] blocks) =>
        new(blocks, blocks.Where(b => b.Kind == LocatedBlockKind.ImageAnchor).Select((b, i) => new LocatedImage(
            "r1", "/media/image.png", b.Locator.ImageHash ?? "hash", i, "image/png", 10, b.Locator)).ToList(), [], true, "test");

    private static LocatedBlock Paragraph(int index, string text, string? style = null, string? imageHash = null) =>
        new(index, imageHash is null ? LocatedBlockKind.Paragraph : LocatedBlockKind.ImageAnchor, text,
            new LocatedLocator("/word/document.xml", index, ParagraphIndex: index,
                ImageHash: imageHash, ImageOccurrenceOrdinal: imageHash is null ? null : 0), StyleName: style);

    private static LocatedBlock Heading(int index, string text) =>
        new(index, LocatedBlockKind.GroupHeading, text, new LocatedLocator("/word/document.xml", index, ParagraphIndex: index));

    [Fact]
    public void Colon_entry_keeps_raw_label_description_and_locator_without_approval()
    {
        var parsed = ExplanationParser.Parse(Doc(
            Heading(0, "平台機構"),
            Paragraph(1, "JOG+：按此鍵可使右列橫移伺服寸動前進")));
        var candidate = Assert.Single(parsed.Candidates, c => c.Classification == ExplanationClassification.LabelDescription);
        Assert.Equal("JOG+", candidate.RawLabel);
        Assert.Equal("按此鍵可使右列橫移伺服寸動前進", candidate.Description);
        Assert.Equal(1, candidate.Locations[0].Locator.BodyBlockIndex);
        Assert.DoesNotContain(parsed.Candidates, c => c.Classification == ExplanationClassification.LabelDescription
            && c.RiskCodes.Contains("approved"));
        Assert.Equal(ElementKind.Button, candidate.ElementKind);
    }

    [Fact]
    public void Description_starting_with_a_colon_has_no_invented_label()
    {
        var parsed = ExplanationParser.Parse(Doc(Paragraph(0, "：此處為訊號燈顯示，燈亮則為註明解釋的狀態")));
        var candidate = Assert.Single(parsed.Candidates, c => c.Classification == ExplanationClassification.MissingLabelDescription);
        Assert.Null(candidate.RawLabel);
        Assert.True(string.IsNullOrEmpty(candidate.RawLabel));
        Assert.Contains("訊號燈", candidate.Description);
        Assert.Contains("missing-label", candidate.RiskCodes);
    }

    [Fact]
    public void Group_headings_navigation_and_software_table_do_not_become_button_definitions()
    {
        var table = new LocatedBlock(2, LocatedBlockKind.Table,
            "打开人机界面→选择Common Settings→Securtiy Password(P)",
            new LocatedLocator("/word/document.xml", 2, TableIndex: 0),
            TableHeader: ["打开人机界面→选择Common Settings→Securtiy Password(P)"],
            TableRows: []);
        var parsed = ExplanationParser.Parse(Doc(
            Heading(0, "平台機構"),
            Paragraph(1, "自動画面      Automatically      โดยอัตโนมัติ"),
            table));
        Assert.Contains(parsed.Candidates, c => c.Classification == ExplanationClassification.GroupHeading && c.RawLabel == "平台機構");
        Assert.Contains(parsed.Candidates, c => c.Classification == ExplanationClassification.NavigationMultilingual
            && c.RiskCodes.Contains("language-contrast-not-alias"));
        Assert.Contains(parsed.Candidates, c => c.Classification == ExplanationClassification.TableInstruction
            && c.RiskCodes.Contains("software-settings-table"));
        Assert.DoesNotContain(parsed.Candidates, c => c.Classification == ExplanationClassification.LabelDescription);
    }

    [Fact]
    public void Equivalent_descriptions_differing_only_by_whitespace_merge_and_keep_all_locations()
    {
        var parsed = ExplanationParser.Parse(Doc(
            Heading(0, "手臂機構"),
            Paragraph(1, "吸真空：按此鍵可使手臂進入真空狀態"),
            Paragraph(2, "吸真空 : 按此鍵可使手臂進入 真空狀態")));
        var candidates = parsed.Candidates.Where(c => c.Classification == ExplanationClassification.LabelDescription
            && c.LabelKey == "吸真空").ToList();
        var candidate = Assert.Single(candidates);
        Assert.Equal(2, candidate.Locations.Count);
        Assert.Contains(parsed.Groups, g => g.LabelKey == "吸真空" && g.Candidates.Count == 1);
    }

    [Fact]
    public void Total_output_variants_are_kept_as_separate_context_candidates()
    {
        var parsed = ExplanationParser.Parse(Doc(
            Heading(0, "四軸手臂"),
            Paragraph(1, "總產量：此處顯示機器總共投板片數"),
            Paragraph(2, "總產量：此處顯示機器總共收板片數"),
            Paragraph(3, "總產量：此處顯示可清零批次數量")));
        var candidates = parsed.Candidates.Where(c => c.LabelKey == "總產量").ToList();
        Assert.Equal(3, candidates.Count);
        Assert.Contains(candidates, c => c.Description.Contains("投板"));
        Assert.Contains(candidates, c => c.Description.Contains("收板"));
        Assert.Contains(candidates, c => c.Description.Contains("批次"));
        Assert.Equal(3, candidates.Select(c => c.ContextKey).Distinct().Count());
        var group = parsed.Groups.Single(g => g.LabelKey == "總產量");
        Assert.Equal(nameof(ExplanationClassification.SameLabelVariants), group.Classification);
        Assert.DoesNotContain(parsed.Groups.SelectMany(g => g.Candidates), c => c.LabelKey == "總產量" && c.Description == "");

        var (display2, _) = (candidates[0], candidates[1]);
        Assert.NotEqual(display2.Fingerprint, candidates[2].Fingerprint);
    }

    [Fact]
    public void Template_proposal_preserves_group_and_direction_and_rejects_direction_changes()
    {
        static ExplanationCandidate C(string label, string description, string heading) => new(
            $"{label}-{description}", label, ExplanationParser.LabelKey(label), description,
            ExplanationParser.DescriptionKey(description), ExplanationParser.ContextKey(heading, label, description),
            "{}", heading, null, ExplanationClassification.LabelDescription, ElementKind.Button,
            [new ExplanationLocation(new LocatedLocator("/word/document.xml", 0), description, "h")], [], false);

        var good = TemplateProposalEngine.Propose([
            C("左橫移", "按此鍵可使平台機構向左橫移", "平台機構"),
            C("右橫移", "按此鍵可使平台機構向右橫移", "平台機構"),
        ]);
        Assert.NotNull(good);
        Assert.True(good!.BackfillVerified);
        Assert.Contains("{group}", good.Template);
        Assert.Contains("{1}", good.Template);

        var bad = TemplateProposalEngine.Propose([
            C("左橫移", "按此鍵可使平台機構向左橫移", "平台機構"),
            C("右橫移", "按此鍵可使平台機構向左橫移", "平台機構"),
        ]);
        Assert.Null(bad);
    }

    [Fact]
    public void Image_adjacency_is_a_candidate_without_invented_box_or_ocr()
    {
        var parsed = ExplanationParser.Parse(Doc(
            Paragraph(0, "", imageHash: "abc"),
            Paragraph(1, "第一段相鄰說明"),
            Paragraph(2, "第二段相鄰說明"),
            Paragraph(3, "第三段相鄰說明"),
            Paragraph(4, "第四段不相關")));
        var image = Assert.Single(parsed.Candidates, c => c.Classification == ExplanationClassification.ImageAdjacency);
        Assert.True(image.HasImageAdjacencyOnly);
        Assert.Contains("no-box-no-ocr", image.RiskCodes);
        Assert.Equal(4, image.Locations.Count);
        Assert.All(image.Locations, l => Assert.Null(l.Locator.VerifiedPageNumber));
        Assert.Contains("第三段相鄰說明", image.Description);
        Assert.DoesNotContain("第四段不相關", image.Description);
    }

    [RealExplanationFact]
    public void Real_explanation_document_matches_known_anchors_without_changing_the_original()
    {
        var path = RealExplanationFile.Path();
        var copy = Path.Combine(Path.GetTempPath(), "ms-explanation-" + Guid.NewGuid().ToString("N") + ".docx");
        try
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var output = File.Create(copy)) input.CopyTo(output);
            var hashBefore = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(copy)));
            Assert.Equal(RealExplanationFile.Hash, hashBefore);
            var located = DocxLocatedReader.Read(copy);
            var parsed = ExplanationParser.Parse(located);
            Assert.True(parsed.Stats.ColonCandidates > 2400, $"冒号候选 {parsed.Stats.ColonCandidates}");
            Assert.Equal(1967, parsed.Stats.NormalizedLabels);
            Assert.Equal(2, parsed.Stats.MissingLabelDescriptions);
            Assert.Equal(5, parsed.Stats.NavigationLines);
            Assert.Equal(1, parsed.Stats.Tables);
            Assert.Equal(38, parsed.Stats.ImageOccurrences);
            Assert.Equal(37, parsed.Stats.UniqueMedia);
            Assert.True(parsed.Stats.SameLabelVariantGroups >= 150);
            Assert.Contains(parsed.Candidates, c => c.RawLabel == "JOG+" && c.Description.Contains("前進"));
            Assert.Contains(parsed.Candidates, c => c.RawLabel == "JOG-" && c.Description.Contains("後退"));
            Assert.Contains(parsed.Candidates, c => c.RawLabel == "總產量");
            Assert.Contains(parsed.Candidates, c => c.Classification == ExplanationClassification.TableInstruction);
            Assert.Equal(hashBefore, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(copy))));
        }
        finally
        {
            if (File.Exists(copy)) File.Delete(copy);
        }
    }
}

/// <summary>The located DOCX reader must keep pictures inside table cells and must not claim a complete structure.</summary>
public sealed class DocxLocatedReaderTests
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==");

    [Fact]
    public void Table_cell_picture_keeps_cell_locator_and_text_box_reports_incomplete_structure()
    {
        var path = CreateDocument();
        try
        {
            var located = DocxLocatedReader.Read(path);
            var image = Assert.Single(located.Images);
            Assert.Equal(0, image.Locator.TableIndex);
            Assert.Equal(1, image.Locator.RowIndex);
            Assert.Equal(0, image.Locator.CellIndex);
            Assert.Contains(located.Blocks, b => b.Kind == LocatedBlockKind.ImageAnchor);
            var table = Assert.Single(located.Blocks.Where(b => b.Kind == LocatedBlockKind.Table));
            Assert.NotNull(table.CellLocators);
            Assert.Contains(table.CellLocators!, c => c.RowIndex == 1 && c.CellIndex == 0);
            Assert.False(located.StructureComplete);
            Assert.Contains(located.Warnings, w => w.Contains("文本框", StringComparison.Ordinal));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Plain_document_without_pictures_is_structure_complete()
    {
        var path = Path.Combine(Path.GetTempPath(), "ms-located-plain-" + Guid.NewGuid().ToString("N") + ".docx");
        using (var document = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(path,
                   DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text("JOG+：按此鍵前進")))));
            main.Document.Save();
        }
        try
        {
            var located = DocxLocatedReader.Read(path);
            Assert.True(located.StructureComplete);
            Assert.Empty(located.Images);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static string CreateDocument()
    {
        var path = Path.Combine(Path.GetTempPath(), "ms-located-" + Guid.NewGuid().ToString("N") + ".docx");
        using var document = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(path,
            DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();
        main.Document = new Document(new Body());
        var imagePart = main.AddImagePart(DocumentFormat.OpenXml.Packaging.ImagePartType.Png);
        using (var png = new MemoryStream(OnePixelPng)) imagePart.FeedData(png);
        var relationshipId = main.GetIdOfPart(imagePart);
        var inline = new DocumentFormat.OpenXml.Drawing.Wordprocessing.Inline(
            new DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent { Cx = 914400L, Cy = 914400L },
            new DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties { Id = 1U, Name = "Picture 1" },
            new DocumentFormat.OpenXml.Drawing.Graphic(
                new DocumentFormat.OpenXml.Drawing.GraphicData(
                    new DocumentFormat.OpenXml.Drawing.Pictures.Picture(
                        new DocumentFormat.OpenXml.Drawing.Pictures.NonVisualPictureProperties(
                            new DocumentFormat.OpenXml.Drawing.Pictures.NonVisualDrawingProperties
                                { Id = 0U, Name = "image.png" },
                            new DocumentFormat.OpenXml.Drawing.Pictures.NonVisualPictureDrawingProperties()),
                        new DocumentFormat.OpenXml.Drawing.Pictures.BlipFill(
                            new DocumentFormat.OpenXml.Drawing.Blip { Embed = relationshipId },
                            new DocumentFormat.OpenXml.Drawing.Stretch(new DocumentFormat.OpenXml.Drawing.FillRectangle())),
                        new DocumentFormat.OpenXml.Drawing.Pictures.ShapeProperties()))
                { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
        {
            DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U,
        };
        var table = new Table(
            new TableRow(new TableCell(new Paragraph(new Run(new Text("標籤"))))),
            new TableRow(new TableCell(new Paragraph(new Run(new Drawing(inline))))));
        var shape = new DocumentFormat.OpenXml.Vml.Shape(
            new DocumentFormat.OpenXml.Vml.TextBox(
                new TextBoxContent(new Paragraph(new Run(new Text("框內文字"))))))
        {
            Style = "width:100pt;height:50pt",
        };
        var textBox = new Paragraph(new Run(new Picture(shape)));
        main.Document.Body!.Append(new Paragraph(new Run(new Text("正文"))), table, textBox);
        main.Document.Save();
        return path;
    }
}
