using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Model;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Translation;

/// <summary>What a whole-document translation did.</summary>
/// <param name="OutputPath">The written .docx.</param>
/// <param name="Paragraphs">Paragraphs whose text was replaced.</param>
/// <param name="Sentences">Distinct sentences sent to the engine.</param>
/// <param name="Characters">Characters of source text sent.</param>
/// <param name="Skipped">Paragraphs left alone because they contain no letters or no text nodes.</param>
public sealed record WordTranslateResult(string OutputPath, int Paragraphs, int Sentences, int Characters, int Skipped);

/// <summary>
/// Translates a whole .docx while keeping its formatting: every style, picture, table and page layout stays, and only
/// the text nodes are replaced.
///
/// Why this exists instead of using a document-translation service: Google's web document channel
/// (<c>op=docs</c>, rpcids=LBEnTe) answers a plain HTTP replay with the original file, and through a real browser it
/// answered <c>DocumentTranslationFailure</c> for a 977 KB manual and sent no request at all for a small one. Measured
/// on a proxy exit, that channel is not dependable. Rewriting the text nodes with the already working sentence engine
/// is. It uses the configured provider (including a Cloud glossary when enabled), but intentionally does not read from or
/// write to the sentence translation memory because this path can translate arbitrary external documents.
///
/// Formatting trade-off: translation happens per paragraph, not per run. A paragraph whose words carry different
/// character formatting (one bold phrase inside normal text) gets the formatting of its first run for the whole
/// translated sentence. Paragraph-level formatting, fonts of the first run, tables, pictures and headers are untouched.
/// The translator deliberately does not guess a paragraph's language: mixed-language and already-translated paragraphs
/// that contain letters are sent to the configured provider as well.
/// </summary>
public sealed partial class WordTranslator(ITranslationProvider provider, IReadOnlyList<Term>? terms = null)
{
    private const int BatchSize = 40;

    private static readonly ILogger Log = AppLog.For("WordTranslate");

    /// <summary>Placeholders wrapped in tokens so the engine cannot translate what is inside them.</summary>
    [GeneratedRegex(@"\{[^{}\r\n]{1,40}\}|【待確認】")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"WPZ\s*(\d+)\s*ZPW", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderToken();

    [GeneratedRegex(@"\p{L}")]
    private static partial Regex Letter();

    /// <summary>
    /// Translates <paramref name="inputPath"/> into <paramref name="targetLanguage"/> and writes a copy. The input file
    /// is never modified.
    /// </summary>
    public async Task<WordTranslateResult> TranslateAsync(string inputPath, string targetLanguage, string? outputPath = null,
        IProgress<TranslationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(inputPath))
            throw new InvalidOperationException($"找不到文件：{inputPath}");
        if (!string.Equals(Path.GetExtension(inputPath), ".docx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("整份翻译目前只支持 .docx。旧版 .doc 请先用 Word 另存为 .docx。");

        outputPath = Path.GetFullPath(outputPath ?? DefaultOutputPath(inputPath, targetLanguage));
        if (string.Equals(Path.GetFullPath(inputPath), outputPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("输出文件不能覆盖原文件。");

        var outputDirectory = Path.GetDirectoryName(outputPath)!;
        Directory.CreateDirectory(outputDirectory);
        var stagingPath = Path.Combine(outputDirectory,
            $".{Path.GetFileName(outputPath)}.{Guid.NewGuid():N}.tmp");
        var started = Stopwatch.GetTimestamp();
        try
        {
        File.Copy(inputPath, stagingPath, overwrite: false);

        // Read the distinct sentences, then translate, then reopen and write. The document cannot stay open across the
        // translation because that is a long await, and objects from a closed document are detached from the file.
        List<string> unique;
        int skipped;
        using (var document = WordprocessingDocument.Open(stagingPath, true))
        {
            var sentences = new List<string>();
            skipped = 0;
            foreach (var text in ParagraphTexts(document))
            {
                if (!NeedsTranslation(text))
                {
                    skipped++;
                    continue;
                }
                sentences.Add(text);
            }
            unique = sentences.Distinct(StringComparer.Ordinal).ToList();
        }

        Log.LogInformation("整份翻译开始：{File} → {Language}，去重后 {Sentences} 句",
            Path.GetFileName(inputPath), targetLanguage, unique.Count);

        var translations = new Dictionary<string, string>(StringComparer.Ordinal);
        var characters = 0;
        for (var offset = 0; offset < unique.Count; offset += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = unique.Skip(offset).Take(BatchSize).ToList();
            var protectedTexts = batch.Select(ProtectText).ToList();

            var results = await provider.TranslateAsync(protectedTexts.Select(p => p.Text).ToList(),
                ManualLanguages.Source, targetLanguage, cancellationToken);
            if (results.Count != batch.Count)
                throw new InvalidOperationException($"{provider.Name} 返回了 {results.Count} 条译文，应为 {batch.Count} 条。");

            for (var i = 0; i < batch.Count; i++)
                translations[batch[i]] = Unprotect(results[i], protectedTexts[i].Keep);

            characters += protectedTexts.Sum(p => p.Text.Length);
            progress?.Report(new TranslationProgress(targetLanguage, Math.Min(offset + batch.Count, unique.Count), unique.Count));
        }

        var replaced = 0;
        using (var document = WordprocessingDocument.Open(stagingPath, true))
        {
            foreach (var paragraph in Collect(document))
            {
                var runs = ParagraphTexts(paragraph);
                if (runs.Count == 0)
                    continue;
                // Matched by text, not by position: the second pass builds a fresh object tree, so nothing collected
                // while reading can be written back.
                if (!translations.TryGetValue(string.Concat(runs.Select(r => r.Text)), out var translated)
                    || translated.Length == 0)
                    continue;

                // The translated sentence goes into the first run, which carries the paragraph's dominant formatting;
                // the remaining runs keep their formatting but lose their text, so no stale source text is left behind.
                runs[0].Text = translated;
                runs[0].Space = SpaceProcessingModeValues.Preserve;
                for (var i = 1; i < runs.Count; i++)
                    runs[i].Text = string.Empty;
                replaced++;
            }
            if (document.MainDocumentPart?.Document is { } mainDocument)
                mainDocument.Save();
        }

        Commit(stagingPath, outputPath);
        Log.LogInformation("整份翻译完成：{File} → {Output}，替换 {Paragraphs} 段，{Sentences} 句 {Characters} 字符，{Ms} ms",
            Path.GetFileName(inputPath), Path.GetFileName(outputPath), replaced, unique.Count, characters, AppLog.Since(started));

        return new WordTranslateResult(outputPath, replaced, unique.Count, characters, skipped);
        }
        finally
        {
            // A failed or cancelled translation must leave both the chosen output and the input untouched.
            if (File.Exists(stagingPath))
                File.Delete(stagingPath);
        }
    }

    /// <summary>Text of every paragraph that has text at all, in document order.</summary>
    private static IEnumerable<string> ParagraphTexts(WordprocessingDocument document) =>
        Collect(document)
            .Select(p => string.Concat(ParagraphTexts(p).Select(t => t.Text)))
            .Where(text => text.Length > 0);

    /// <summary>
    /// Text nodes owned by this paragraph. A text box nested in a body paragraph contains its own paragraphs; their text
    /// must not be folded into or erased with the surrounding body paragraph.
    /// </summary>
    private static List<Text> ParagraphTexts(Paragraph paragraph) =>
        paragraph.Descendants<Text>()
            .Where(text => ReferenceEquals(text.Ancestors<Paragraph>().FirstOrDefault(), paragraph))
            .ToList();

    /// <summary>Body paragraphs, table cells, headers and footers. Text boxes and footnotes are left as they are.</summary>
    private static List<Paragraph> Collect(WordprocessingDocument document)
    {
        var paragraphs = new List<Paragraph>();
        var main = document.MainDocumentPart;
        if (main?.Document?.Body is { } body)
            paragraphs.AddRange(body.Descendants<Paragraph>().Where(p => !p.Ancestors<TextBoxContent>().Any()));

        foreach (var header in main?.HeaderParts ?? [])
            if (header?.Header is { } h)
                paragraphs.AddRange(h.Descendants<Paragraph>().Where(p => !p.Ancestors<TextBoxContent>().Any()));

        foreach (var footer in main?.FooterParts ?? [])
            if (footer?.Footer is { } f)
                paragraphs.AddRange(f.Descendants<Paragraph>().Where(p => !p.Ancestors<TextBoxContent>().Any()));

        return paragraphs;
    }

    /// <summary>Text with no letter needs no translation. Language detection is intentionally not guessed.</summary>
    private static bool NeedsTranslation(string text) =>
        text.Length > 0 && Letter().IsMatch(PlaceholderToken().Replace(Placeholder().Replace(text, ""), ""));

    /// <summary>
    /// Wraps <c>{變數}</c> and 【待確認】 in ASCII tokens. Without this the engine translates the words inside a
    /// placeholder, which then no longer matches the variable it refers to.
    /// </summary>
    public static (string Text, List<string> Keep) Protect(string text)
    {
        var keep = new List<string>();
        var result = Placeholder().Replace(text, match =>
        {
            keep.Add(match.Value);
            return $"WPZ{keep.Count - 1}ZPW";
        });
        return (result, keep);
    }

    /// <summary>
    /// Wraps <c>{變數}</c> and 【待確認】 in ASCII tokens, and — unlike the batch path, which uses the glossary — also the
    /// terms marked 不要翻譯, so the whole-document route protects the same words the workbench does.
    /// </summary>
    private (string Text, List<string> Keep) ProtectText(string text)
    {
        var protectedTerms = (terms ?? []).Where(t => t.DoNotTranslate)
            .SelectMany(t => t.SourceForms).Where(t => t.Length > 0)
            .OrderByDescending(t => t.Length).Distinct(StringComparer.Ordinal).ToList();
        var alternatives = new[] { Placeholder().ToString() }.Concat(protectedTerms.Select(Regex.Escape));
        var keep = new List<string>();
        var current = Regex.Replace(text, string.Join("|", alternatives), match =>
        {
            keep.Add(match.Value);
            return $"WPZ{keep.Count - 1}ZPW";
        });
        return (current, keep);
    }

    public static string Unprotect(string translated, List<string> keep)
    {
        if (keep.Count == 0)
            return translated;
        ValidateTokens(translated, keep.Count);
        return PlaceholderToken().Replace(translated, match =>
        {
            var index = int.Parse(match.Groups[1].Value);
            return index >= 0 && index < keep.Count ? keep[index] : match.Value;
        });
    }

    private static void ValidateTokens(string translated, int expected)
    {
        var counts = new int[expected];
        foreach (Match match in PlaceholderToken().Matches(translated))
        {
            var index = int.Parse(match.Groups[1].Value);
            if (index < 0 || index >= expected)
                throw new InvalidOperationException($"机器翻译返回了未知的保护标记 WPZ{index}ZPW，未写入文件。");
            counts[index]++;
        }
        var invalidIndex = Array.FindIndex(counts, count => count != 1);
        if (invalidIndex >= 0)
            throw new InvalidOperationException(
                $"机器翻译未完整保留变量或不翻译术语（保护标记 WPZ{invalidIndex}ZPW 出现 {counts[invalidIndex]} 次），未写入文件。");
    }

    private static void Commit(string stagingPath, string outputPath)
    {
        if (File.Exists(outputPath))
            File.Replace(stagingPath, outputPath, null);
        else
            File.Move(stagingPath, outputPath);
    }

    /// <summary><c>說明書.docx</c> becomes <c>說明書.en.docx</c> next to it.</summary>
    public static string DefaultOutputPath(string inputPath, string targetLanguage) =>
        Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(inputPath)) ?? ".",
            $"{Path.GetFileNameWithoutExtension(inputPath)}.{targetLanguage}{Path.GetExtension(inputPath)}");
}
