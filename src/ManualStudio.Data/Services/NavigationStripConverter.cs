using ManualStudio.Core.Content;
using ManualStudio.Import;
using ManualStudio.Language;
using ManualStudio.Ocr;

namespace ManualStudio.Data.Services;

/// <summary>
/// Reference import of old manuals: the "螢幕的切換" section shows the navigation bar and then one enlarged picture per button.
/// The pictures are dropped; the button texts are read from the bar with OCR and written as "按鈕：釋義" lines taken from the
/// label library (the old manual's own sentence is the fallback when the library has no description).
/// </summary>
public static class NavigationStripConverter
{
    private const int MaxImages = 12;

    /// <summary>Returns how many sections were converted.</summary>
    public static async Task<int> ConvertAsync(ImportedDocument document, IOcrEngine ocr, LabelMatcher matcher,
        IReadOnlyCollection<string> ignore, CancellationToken cancellationToken = default)
    {
        var converted = 0;
        foreach (var section in document.AllSections())
        {
            if (!IsCandidate(section))
                continue;
            var images = section.Blocks.OfType<ImageBlock>().ToList();
            var reads = new Dictionary<ImageBlock, IReadOnlyList<string>>();
            foreach (var image in images)
            {
                if (!document.Images.TryGetValue(image.Asset, out var picture))
                    continue;
                reads[image] = await ReadLabelsAsync(picture.Data, picture.Extension, ocr, ignore, cancellationToken);
            }

            var strip = reads.Where(r => r.Value.Count(l => matcher.Suggest(Lookup(l)) is { Source: not LabelSource.Pattern }) >= 2)
                .OrderByDescending(r => r.Value.Count).Select(r => r.Key).FirstOrDefault();
            if (strip is null)
                continue;
            Rewrite(section, strip, reads, matcher);
            converted++;
        }
        return converted;
    }

    private static bool IsCandidate(ImportedSection section) =>
        (section.Title.Contains("切換") || section.Title.Contains("切换"))
        && section.Blocks.OfType<ImageBlock>().Count() is > 1 and <= MaxImages
        && !section.Blocks.OfType<ScreenBlock>().Any();

    private static string Lookup(string label) => ChineseConverter.Shared.ToTaiwan(label);

    private static async Task<IReadOnlyList<string>> ReadLabelsAsync(byte[] data, string extension, IOcrEngine ocr,
        IReadOnlyCollection<string> ignore, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Path.GetTempPath(), $"ms-nav-{Guid.NewGuid():N}{extension}");
        try
        {
            await File.WriteAllBytesAsync(path, data, cancellationToken);
            var texts = await ocr.RecognizeAsync(path, cancellationToken);
            return ScreenText.ReadingOrder(ScreenText.LabelTexts(texts, ignore)).Select(t => t.Text.Trim()).ToList();
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    private static void Rewrite(ImportedSection section, ImageBlock strip,
        Dictionary<ImageBlock, IReadOnlyList<string>> reads, LabelMatcher matcher)
    {
        var labels = reads[strip].Where(l => matcher.Suggest(Lookup(l)) is not null).Distinct().ToList();
        var sentences = new Dictionary<string, string>();
        var rebuilt = new List<Block>();
        var stripAt = 0;
        var blocks = section.Blocks;
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block == strip)
            {
                stripAt = rebuilt.Count;
                continue;
            }
            if (block is not ImageBlock crop)
            {
                rebuilt.Add(block);
                continue;
            }
            // A single-button picture is dropped; the sentence under it is kept only when it is the only description we have.
            var own = reads.TryGetValue(crop, out var read) ? read.FirstOrDefault(l => labels.Contains(l)) : null;
            if (i + 1 < blocks.Count && blocks[i + 1] is ParagraphBlock sentence && own is not null)
            {
                sentences[own] = sentence.Text;
                i++;
            }
        }

        var lines = labels.Select(label =>
        {
            var suggestion = matcher.Suggest(Lookup(label));
            var description = !string.IsNullOrWhiteSpace(suggestion?.Description) ? suggestion!.Description
                : sentences.GetValueOrDefault(label, "");
            return new ParagraphBlock { Text = description.Length == 0 ? $"{label}：【待確認】" : $"{label}：{description}" };
        }).ToList<Block>();

        rebuilt.InsertRange(stripAt, lines);
        blocks.Clear();
        blocks.AddRange(rebuilt);
    }
}
