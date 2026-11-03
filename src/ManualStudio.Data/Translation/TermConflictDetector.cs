using ManualStudio.Core.Model;

namespace ManualStudio.Data.Translation;

/// <summary>
/// Where a translation ignores a glossary term that appears in the source. Reported as a note on the job (not a blocker):
/// the term base is advice the reviewer resolves, and the release gate still shows the sentence.
/// </summary>
public static class TermConflictDetector
{
    public static IReadOnlyList<string> Detect(IReadOnlyList<Term> terms, string language,
        IEnumerable<(string Source, string Target)> pairs)
    {
        var active = terms.Where(term => term.In(language) is { Length: > 0 }).ToList();
        if (active.Count == 0) return [];
        var conflicts = new List<string>();
        foreach (var (source, target) in pairs)
        {
            foreach (var term in active)
            {
                var expected = term.In(language)!;
                if (!source.Contains(term.Source, StringComparison.Ordinal)) continue;
                if (target.Contains(expected, StringComparison.Ordinal)) continue;
                conflicts.Add($"「{term.Source}」应译为「{expected}」：{Excerpt(source)}");
            }
        }
        return conflicts.Distinct(StringComparer.Ordinal).ToList();
    }

    private static string Excerpt(string text) => text.Length <= 24 ? text : text[..24] + "…";
}
