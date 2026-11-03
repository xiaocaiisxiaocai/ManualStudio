using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ManualStudio.Translation;
using Xunit;

namespace ManualStudio.Tests;

/// <summary>
/// Whole-document translation (plan B) imports aligned paragraphs into the translation memory. Alignment must stay
/// positional, ignore empty paragraphs, and never import text that is not an existing memory segment.
/// </summary>
public sealed class WordParagraphsTests
{
    private static byte[] Docx(params string[] paragraphs)
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body(paragraphs
                .Select(text => (OpenXmlElement)new Paragraph(new Run(new Text(text))))
                .ToList()));
            main.Document.Save();
        }
        return stream.ToArray();
    }

    [Fact]
    public void Empty_paragraphs_are_ignored()
    {
        var text = WordParagraphs.Read(Docx("第一段", "", "第二段"));
        Assert.Equal(["第一段", "第二段"], text);
    }

    [Fact]
    public void Paragraphs_are_paired_by_position_and_filtered_by_memory_segments()
    {
        var source = Docx("按此鍵前進。", "壓力 {P} 過高。", "這兩句不在記憶中。");
        var translated = Docx("Press forward.", "Pressure {P} too high.", "Not in memory.");

        var pairs = WordParagraphs.Pairs(source, translated, new HashSet<string>(["按此鍵前進。", "壓力 {P} 過高。"]));

        Assert.Equal(2, pairs.Count);
        Assert.Equal(("按此鍵前進。", "Press forward."), pairs[0]);
        Assert.Equal(("壓力 {P} 過高。", "Pressure {P} too high."), pairs[1]);
    }

    [Fact]
    public void Untranslated_paragraphs_are_not_imported()
    {
        var source = Docx("ID-100", "按此鍵前進。");
        var translated = Docx("ID-100", "Press forward.");

        var pairs = WordParagraphs.Pairs(source, translated, new HashSet<string>(["ID-100", "按此鍵前進。"]));

        var pair = Assert.Single(pairs);
        Assert.Equal("按此鍵前進。", pair.Source);
    }

    [Fact]
    public void Shorter_document_pairs_only_what_both_sides_have()
    {
        var source = Docx("一", "二", "三");
        var translated = Docx("One", "Two");

        var pairs = WordParagraphs.Pairs(source, translated, new HashSet<string>(["一", "二", "三"]));

        Assert.Equal(2, pairs.Count);
        Assert.Equal(("一", "One"), pairs[0]);
        Assert.Equal(("二", "Two"), pairs[1]);
    }
}
