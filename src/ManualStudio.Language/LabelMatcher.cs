using System.Text.RegularExpressions;
using ManualStudio.Core.Model;

namespace ManualStudio.Language;

public enum LabelSource
{
    /// <summary>Exact label or alias in the library.</summary>
    Library,

    /// <summary>A library label that differs by an OCR-style slip.</summary>
    LibraryFuzzy,

    /// <summary>Generated from a sentence template.</summary>
    Pattern,
}

public sealed record LabelSuggestion(
    string Description,
    ElementKind Kind,
    string? LabelEn,
    LabelSource Source,
    LabelEntry? Entry,
    LabelPattern? Pattern)
{
    public string SourceText => Source switch
    {
        LabelSource.Library => "释义库",
        LabelSource.LibraryFuzzy => $"释义库（近似「{Entry?.Label}」）",
        _ => "句式模板",
    };
}

/// <summary>
/// Finds the fixed description for a screen label: exact library entry (most specific scope wins),
/// then a library entry that differs only by an OCR slip, then the first matching sentence template.
/// </summary>
public sealed partial class LabelMatcher
{
    private readonly IReadOnlyList<LabelEntry> _entries;
    private readonly IReadOnlyList<(LabelPattern Pattern, Regex Regex)> _patterns;

    public LabelMatcher(IEnumerable<LabelEntry> entries, IEnumerable<LabelPattern> patterns)
    {
        _entries = entries.ToList();
        _patterns = patterns
            .OrderBy(p => p.Priority).ThenBy(p => p.Id)
            .Select(p => (p, TryCompile(p.Regex)))
            .Where(p => p.Item2 is not null)
            .Select(p => (p.p, p.Item2!))
            .ToList();
    }

    [GeneratedRegex(@"\{(group|label|\d)(?:\|([^}]*))?\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    private static Regex? TryCompile(string pattern)
    {
        try
        {
            return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public static bool IsVisible(LabelEntry entry, MachineLineage? lineage) => entry.Scope switch
    {
        ModuleScope.Builtin => true,
        ModuleScope.Series => lineage is not null && entry.SeriesId is not null && entry.SeriesId == lineage.SeriesId,
        ModuleScope.Machine => lineage is not null && entry.MachineId is int id && lineage.Depth(id) >= 0,
        _ => false,
    };

    private static int Rank(LabelEntry entry, MachineLineage? lineage) => entry.Scope switch
    {
        ModuleScope.Machine when lineage is not null && entry.MachineId is int id => lineage.Depth(id),
        ModuleScope.Series => 10_000,
        _ => 20_000,
    };

    private IEnumerable<LabelEntry> Visible(MachineLineage? lineage) => _entries.Where(e => IsVisible(e, lineage));

    public static bool Matches(LabelEntry entry, string normalized) =>
        TextMatching.Normalize(entry.Label) == normalized || entry.Aliases.Any(a => TextMatching.Normalize(a) == normalized);

    public LabelEntry? FindExact(string label, MachineLineage? lineage = null)
    {
        var key = TextMatching.Normalize(label);
        return key.Length == 0 ? null : Visible(lineage)
            .Where(e => Matches(e, key))
            .OrderBy(e => Rank(e, lineage)).ThenBy(e => e.Id)
            .FirstOrDefault();
    }

    /// <summary>Library entries that probably are the same label (for OCR slips and for duplicate checks when adding).</summary>
    public IReadOnlyList<LabelEntry> FindSimilar(string label, MachineLineage? lineage = null)
    {
        var key = TextMatching.Normalize(label);
        return Visible(lineage)
            .Where(e => !Matches(e, key))
            .Select(e => (Entry: e, Score: new[] { e.Label }.Concat(e.Aliases)
                .Select(a => TextMatching.Normalize(a))
                .Where(a => TextMatching.IsLikelySameLabel(a, key))
                .Select(a => TextMatching.EditSimilarity(a, key))
                .DefaultIfEmpty(0).Max()))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).ThenBy(x => Rank(x.Entry, lineage))
            .Select(x => x.Entry)
            .ToList();
    }

    public LabelSuggestion? Suggest(string label, string? group = null, MachineLineage? lineage = null)
    {
        var display = label.Trim().Normalize(System.Text.NormalizationForm.FormKC);
        if (display.Length == 0)
            return null;

        if (FindExact(display, lineage) is { } entry)
            return new LabelSuggestion(Fill(entry.Description, display, group, null), entry.Kind, entry.LabelEn, LabelSource.Library, entry, null);

        // Only trust an OCR-slip match when it is unambiguous: 精板時間 is one character away from both 積板時間 and 放板時間.
        var similar = FindSimilar(display, lineage);
        if (similar.Count > 0 && (similar.Count == 1 || SimilarityTo(similar[0], display) > SimilarityTo(similar[1], display)))
            return new LabelSuggestion(Fill(similar[0].Description, display, group, null), similar[0].Kind, similar[0].LabelEn, LabelSource.LibraryFuzzy, similar[0], null);

        foreach (var (pattern, regex) in _patterns)
        {
            Match match;
            try
            {
                match = regex.Match(display);
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }
            if (match.Success)
                return new LabelSuggestion(Fill(pattern.Template, display, group, match), pattern.Kind, null, LabelSource.Pattern, null, pattern);
        }
        return null;
    }

    private static double SimilarityTo(LabelEntry entry, string label)
    {
        var key = TextMatching.Normalize(label);
        return new[] { entry.Label }.Concat(entry.Aliases).Max(a => TextMatching.EditSimilarity(TextMatching.Normalize(a), key));
    }

    /// <summary>Fills <c>{1}</c>, <c>{label}</c> and <c>{group|預設}</c> placeholders.</summary>
    public static string Fill(string template, string label, string? group, Match? match)
    {
        var filled = Placeholder().Replace(template, m =>
        {
            var name = m.Groups[1].Value;
            var fallback = m.Groups[2].Success ? m.Groups[2].Value : "";
            return name switch
            {
                "label" => label,
                "group" => string.IsNullOrWhiteSpace(group) ? fallback : group.Trim(),
                _ => match is not null && int.TryParse(name, out var index) && index < match.Groups.Count
                    ? match.Groups[index].Value
                    : fallback,
            };
        });
        return Spaces().Replace(filled, " ").Trim();
    }

    /// <summary>Turns a concrete description back into a reusable one by replacing the group name with <c>{group}</c>.</summary>
    public static string Generalize(string description, string? group) =>
        string.IsNullOrWhiteSpace(group) ? description : description.Replace(group.Trim(), "{group}", StringComparison.Ordinal);
}
