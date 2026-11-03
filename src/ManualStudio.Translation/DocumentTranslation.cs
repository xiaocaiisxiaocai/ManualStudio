using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace ManualStudio.Translation;

/// <summary>
/// A provider that can translate a whole Office document and return it with the layout intact. Kept separate from
/// <see cref="ITranslationProvider"/> so a sentence-only provider simply does not implement it.
/// </summary>
public interface IDocumentTranslationProvider
{
    string Name { get; }

    /// <summary>Translates one .docx and returns the translated bytes.</summary>
    Task<byte[]> TranslateDocumentAsync(ReadOnlyMemory<byte> document, string sourceLanguage, string targetLanguage,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Paragraph-level alignment between a document and its translation. Only paragraphs that exactly match a translation
/// memory segment are imported, so rendering substitutions (variables) never leak into the memory as new "source" text.
/// </summary>
public static class WordParagraphs
{
    public static IReadOnlyList<string> Read(byte[] docx)
    {
        using var stream = new MemoryStream(docx);
        using var document = WordprocessingDocument.Open(stream, false);
        var body = document.MainDocumentPart?.Document?.Body;
        if (body is null) return [];
        return body.Descendants<Paragraph>()
            .Select(paragraph => paragraph.InnerText.Trim())
            .Where(text => text.Length > 0)
            .ToList();
    }

    public static IReadOnlyList<(string Source, string Target)> Pairs(byte[] source, byte[] translated,
        IReadOnlySet<string> allowed)
    {
        var original = Read(source);
        var result = Read(translated);
        var count = Math.Min(original.Count, result.Count);
        var pairs = new List<(string Source, string Target)>(count);
        for (var index = 0; index < count; index++)
        {
            var text = original[index];
            var target = result[index];
            if (target.Length == 0 || !allowed.Contains(text)) continue;
            if (string.Equals(text, target, StringComparison.Ordinal)) continue;
            pairs.Add((text, target));
        }
        return pairs;
    }
}
