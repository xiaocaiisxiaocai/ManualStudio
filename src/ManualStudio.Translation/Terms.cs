using ManualStudio.Core.Model;

namespace ManualStudio.Translation;

public static class TermTools
{
    /// <summary>Terms whose source form appears in the text, longest first (so 原點復歸 is found before 原點).</summary>
    public static IReadOnlyList<Term> FoundIn(string source, IEnumerable<Term> terms) =>
        terms.Where(t => t.SourceForms.Any(f => source.Contains(f, StringComparison.Ordinal)))
            .OrderByDescending(t => t.SourceForms.Max(f => f.Length))
            .ToList();

    /// <summary>
    /// Terms used in the source whose fixed translation is missing from the translated text. Terms without a translation in
    /// the language are not counted (they show up as gaps in the term base instead). Shorter terms contained in a longer
    /// matched term are ignored, so 原點 inside 原點復歸 is not checked separately.
    /// </summary>
    public static IReadOnlyList<Term> Mismatches(string source, string translation, IEnumerable<Term> terms, string language)
    {
        var found = FoundIn(source, terms);
        var mismatches = new List<Term>();
        var covered = new List<string>();
        foreach (var term in found)
        {
            var form = term.SourceForms.Where(f => source.Contains(f, StringComparison.Ordinal)).OrderByDescending(f => f.Length).First();
            if (covered.Any(c => c.Contains(form, StringComparison.Ordinal)))
                continue;
            covered.Add(form);
            if (term.In(language) is { } expected && !translation.Contains(expected, StringComparison.OrdinalIgnoreCase))
                mismatches.Add(term);
        }
        return mismatches;
    }

    /// <summary>Texts machine translation must leave untouched.</summary>
    public static IReadOnlyList<string> DoNotTranslate(IEnumerable<Term> terms) =>
        terms.Where(t => t.DoNotTranslate).SelectMany(t => t.SourceForms).Distinct().ToList();
}
