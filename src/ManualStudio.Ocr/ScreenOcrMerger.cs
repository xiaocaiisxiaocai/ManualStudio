using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Language;

namespace ManualStudio.Ocr;

/// <summary>A recognized text that is not an element yet, with the description the library suggests for it.</summary>
public sealed record OcrCandidate(OcrText Text, string Label, LabelSuggestion? Suggestion, bool Ignored)
{
    public bool Recommended => !Ignored;
}

public sealed record OcrMergeResult(IReadOnlyList<ScreenElement> Elements, IReadOnlyList<OcrCandidate> Candidates, int Located);

/// <summary>
/// Combines OCR output with a screen's element list: existing elements get the position of their label
/// (repeated labels such as two JOG+ are paired in reading order); remaining texts become candidates.
/// </summary>
public static class ScreenOcrMerger
{
    public static OcrMergeResult Merge(IReadOnlyList<ScreenElement> elements, IReadOnlyList<OcrText> ocr,
        LabelMatcher matcher, MachineLineage? lineage, IReadOnlyCollection<string> ignore)
    {
        var joined = ScreenText.JoinWrapped(ocr);
        var labelLike = joined.Where(t => !ScreenText.IsNoise(t, joined)).ToList();
        var texts = ScreenText.ReadingOrder(labelLike.Where(t => !ScreenText.IsSecondaryCaption(t, labelLike)));
        var used = new HashSet<OcrText>();
        var updated = elements.Select(e => e.Clone()).ToList();
        var located = 0;

        // Exact matches first so that a fuzzy match never steals the text of another element.
        foreach (var exactOnly in new[] { true, false })
        {
            foreach (var element in updated.Where(e => e.Box is null && e.Label.Trim().Length > 0))
            {
                var key = TextMatching.Normalize(element.Label);
                var match = texts.FirstOrDefault(t => !used.Contains(t) &&
                    (exactOnly ? TextMatching.Normalize(t.Text) == key : ScreenText.SameLabel(t.Text, element.Label)));
                if (match is null)
                    continue;
                element.Box = match.Box;
                used.Add(match);
                located++;
            }
        }

        // Last chance for what is still unplaced: the OCR dropped or misread a character or two. Only an unambiguous best
        // text counts, so two similar buttons never swap.
        foreach (var element in updated.Where(e => e.Box is null && e.Label.Trim().Length > 0))
        {
            var ranked = texts.Where(t => !used.Contains(t))
                .Select(t => (Text: t, Score: ScreenText.RoughSimilarity(t.Text, element.Label)))
                .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ToList();
            if (ranked.Count == 0 || ranked.Count > 1 && ranked[1].Score >= ranked[0].Score)
                continue;
            element.Box = ranked[0].Text.Box;
            used.Add(ranked[0].Text);
            located++;
        }

        var candidates = new List<OcrCandidate>();
        foreach (var text in texts.Where(t => !used.Contains(t)))
        {
            var suggestion = matcher.Suggest(text.Text, null, lineage);
            // A near-miss of a library label is most likely an OCR slip: use the library spelling.
            var label = suggestion is { Source: LabelSource.LibraryFuzzy, Entry: { } entry } ? entry.Label : text.Text.Trim();
            // Two JOG+ buttons at different positions are two element instances. Only overlapping OCR boxes
            // of the same text are treated as one recognition result.
            if (candidates.Any(c => TextMatching.Normalize(c.Label) == TextMatching.Normalize(label)
                                    && Overlaps(c.Text.Box, text.Box)))
                continue;
            candidates.Add(new OcrCandidate(text, label, suggestion, ScreenText.IsIgnored(label, ignore)));
        }
        return new OcrMergeResult(updated, candidates, located);
    }

    private static bool Overlaps(PixelBox a, PixelBox b)
    {
        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.X + a.Width, b.X + b.Width);
        var bottom = Math.Min(a.Y + a.Height, b.Y + b.Height);
        if (right <= left || bottom <= top) return false;
        var intersection = (right - left) * (bottom - top);
        var smaller = Math.Min(a.Width * a.Height, b.Width * b.Height);
        return smaller > 0 && intersection >= smaller * 0.5;
    }

    /// <summary>Builds the element for an accepted candidate.</summary>
    public static ScreenElement ToElement(OcrCandidate candidate) => new()
    {
        Label = candidate.Label,
        LabelEn = candidate.Suggestion?.LabelEn,
        Kind = candidate.Suggestion?.Kind ?? ElementKind.Button,
        Description = candidate.Suggestion?.Description ?? "",
        Box = candidate.Text.Box,
    };
}
