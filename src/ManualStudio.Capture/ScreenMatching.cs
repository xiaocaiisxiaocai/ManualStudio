using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Language;

namespace ManualStudio.Capture;

/// <summary>A screen block already in the manual.</summary>
/// <param name="Node">Kept as a reference: saving the manual structure gives nodes new ids.</param>
public sealed record ExistingScreen(ManualNode Node, Guid BlockId, string Title, ScreenBlock Block)
{
    public override string ToString() => Title;
}

public enum ScreenStatus
{
    /// <summary>Same texts as the screen in the manual.</summary>
    Unchanged,

    /// <summary>Texts were added or element labels are no longer on the screen.</summary>
    Changed,

    /// <summary>No screen in the manual corresponds to the capture.</summary>
    New,
}

/// <summary>A captured screen paired with the manual screen it shows (or none), and what differs.</summary>
public sealed record ScreenComparison(
    CapturedScreen Capture,
    ExistingScreen? Existing,
    double Similarity,
    IReadOnlyList<string> AddedTexts,
    IReadOnlyList<string> MissingLabels)
{
    public ScreenStatus Status =>
        Existing is null ? ScreenStatus.New
        : AddedTexts.Count > 0 || MissingLabels.Count > 0 ? ScreenStatus.Changed
        : ScreenStatus.Unchanged;
}

/// <summary>
/// Pairs captured screens with the screens of a manual by their texts, and lists what changed: texts that are new on the
/// HMI (neither an element nor on the old screenshot) and element labels that are no longer shown.
/// </summary>
public static class ScreenMatching
{
    public const double MinSimilarity = 0.35;
    private const double TitleBonus = 0.15;

    /// <summary>Label-like texts of an OCR result (values, units, dates and low-confidence reads removed).</summary>
    public static IReadOnlyList<string> Labels(IEnumerable<OcrText> texts, IReadOnlyCollection<string>? ignore = null) =>
        texts.Where(t => !ScreenText.IsNoise(t) && (ignore is null || !ScreenText.IsIgnored(t.Text, ignore)))
            .Select(t => t.Text.Trim())
            .DistinctBy(TextMatching.Normalize)
            .ToList();

    /// <summary>Texts the manual knows for a screen: its element labels and what OCR saw on its screenshot.</summary>
    public static IReadOnlyList<string> Labels(ScreenBlock block, IReadOnlyCollection<string>? ignore = null) =>
        block.Elements.Select(e => e.Label.Trim()).Where(l => l.Length > 0)
            .Concat(Labels(block.OcrTexts ?? [], ignore))
            .DistinctBy(TextMatching.Normalize)
            .ToList();

    /// <summary>Matched texts divided by all distinct texts (a fuzzy Jaccard index).</summary>
    public static double TextSimilarity(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return 0;
        var matched = Matches(a, b).Count;
        return matched / (double)(a.Count + b.Count - matched);
    }

    public static IReadOnlyList<ScreenComparison> Compare(IReadOnlyList<CapturedScreen> captures, IReadOnlyList<ExistingScreen> existing,
        IReadOnlyCollection<string> ignore)
    {
        var captureLabels = captures.ToDictionary(c => c, c => Labels(c.Texts, ignore));
        var existingLabels = existing.ToDictionary(e => e, e => Labels(e.Block, ignore));
        var pairs = (
            from capture in captures
            from screen in existing
            let score = Score(capture, captureLabels[capture], screen, existingLabels[screen])
            where score >= MinSimilarity
            orderby score descending
            select (Capture: capture, Screen: screen, Score: score)).ToList();

        var matched = new Dictionary<CapturedScreen, (ExistingScreen Screen, double Score)>();
        var taken = new HashSet<ExistingScreen>();
        foreach (var (capture, screen, score) in pairs)
            if (!matched.ContainsKey(capture) && taken.Add(screen))
                matched[capture] = (screen, score);

        return captures.Select(c => matched.TryGetValue(c, out var m)
            ? Diff(c, m.Screen, captureLabels[c], existingLabels[m.Screen]) with { Similarity = m.Score }
            : new ScreenComparison(c, null, 0, [], [])).ToList();
    }

    /// <summary>Compares a capture with a chosen manual screen.</summary>
    public static ScreenComparison Diff(CapturedScreen capture, ExistingScreen screen, IReadOnlyCollection<string> ignore) =>
        Diff(capture, screen, Labels(capture.Texts, ignore), Labels(screen.Block, ignore));

    private static ScreenComparison Diff(CapturedScreen capture, ExistingScreen screen,
        IReadOnlyList<string> captured, IReadOnlyList<string> known)
    {
        var elements = screen.Block.Elements.Select(e => e.Label.Trim()).Where(l => l.Length > 0).Distinct().ToList();
        var added = captured.Where(t => !known.Any(k => ScreenText.SameLabel(t, k))).ToList();
        var missing = elements.Where(l => !captured.Any(t => ScreenText.SameLabel(t, l))).ToList();
        return new ScreenComparison(capture, screen, Score(capture, captured, screen, known), added, missing);
    }

    /// <summary>Manual screens that no capture was matched to.</summary>
    public static IReadOnlyList<ExistingScreen> NotCaptured(IReadOnlyList<ScreenComparison> comparisons, IReadOnlyList<ExistingScreen> existing) =>
        existing.Where(e => comparisons.All(c => c.Existing != e)).ToList();

    private static double Score(CapturedScreen capture, IReadOnlyList<string> captured, ExistingScreen screen, IReadOnlyList<string> known)
    {
        var score = TextSimilarity(captured, known);
        if (score > 0 && ScreenText.SameLabel(capture.Title, screen.Title))
            score += TitleBonus;
        return Math.Min(1, score);
    }

    /// <summary>Greedy one-to-one pairing of equal or near-equal texts.</summary>
    private static List<(string A, string B)> Matches(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var used = new HashSet<int>();
        var result = new List<(string, string)>();
        // Normalize once per side; the old code normalized b[i] again for every a, which is the hot loop of a whole-screen
        // comparison. The order of comparisons is unchanged, so the pairing stays identical.
        var aKeys = a.Select(TextMatching.Normalize).ToList();
        var bKeys = b.Select(TextMatching.Normalize).ToList();
        foreach (var exactOnly in new[] { true, false })
        {
            for (var ai = 0; ai < a.Count; ai++)
            {
                var text = a[ai];
                if (result.Any(r => r.Item1 == text))
                    continue;
                var index = -1;
                for (var bi = 0; bi < b.Count; bi++)
                {
                    if (used.Contains(bi))
                        continue;
                    if (exactOnly ? bKeys[bi] == aKeys[ai] : ScreenText.SameLabel(text, b[bi]))
                    {
                        index = bi;
                        break;
                    }
                }
                if (index < 0)
                    continue;
                used.Add(index);
                result.Add((text, b[index]));
            }
        }
        return result;
    }
}
