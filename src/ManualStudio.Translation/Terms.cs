using System.Text;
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

    /// <summary>
    /// Google glossary input in "equivalent term sets" form: a header of language codes, then one row per term spelling.
    /// Do-not-translate terms repeat themselves in every language; empty cells mean "no fixed translation".
    /// </summary>
    public static string GlossaryCsv(IEnumerable<Term> terms)
    {
        var csv = new StringBuilder();
        csv.AppendLine(string.Join(",", ManualLanguages.All));
        foreach (var term in terms)
        {
            var targets = ManualLanguages.Targets.Select(l => term.In(l) ?? "").ToList();
            if (targets.All(t => t.Length == 0))
                continue;
            foreach (var form in term.SourceForms)
                csv.AppendLine(string.Join(",", new[] { form }.Concat(targets).Select(Quote)));
        }
        return csv.ToString();
    }

    private static string Quote(string value) =>
        value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
}
