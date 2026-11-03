using System.Text.RegularExpressions;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;

namespace ManualStudio.Import;

/// <summary>
/// Finds machine-profile values across a fully structured reference manual, then substitutes only values whose meaning is
/// unambiguous across that whole document. BOM data and text printed on HMI screens are source evidence and are never changed.
/// </summary>
public static partial class VariableDetector
{
    // Ordinary model codes and the combined forms used in real manuals: CSLF-200HD, CSL/UF-2200HD, CSL(U)F-2200HD.
    // A short parenthesized variant suffix belongs to the complete model, e.g. CSLR-6606(TH).
    [GeneratedRegex(@"(?<![A-Za-z0-9\-])(?:[A-Z]{3,6}(?:[/／][A-Z]{1,6}|(?:\([A-Z0-9]{1,4}\)|（[A-Z0-9]{1,4}）)[A-Z]{0,4})?)-\d{2,5}[A-Z0-9]{0,6}(?:[ \t]*(?:\([A-Z0-9]{1,6}\)|（[A-Z0-9]{1,6}）))?(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex ModelCode();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:(?:3|三|單|单|1)\s*相(?:\s*(?:3|4|5|三|四|五)\s*[線线])?\s*)?(?:AC\s*)?(?:110|200|220|230|380|400|415|440)\s*V(?:\s*/?\s*\d{2}\s*H[Zz])?", RegexOptions.IgnoreCase)]
    private static partial Regex SupplyVoltage();

    [GeneratedRegex(@"\d+(?:\.\d+)?\s*MPa", RegexOptions.IgnoreCase)]
    private static partial Regex AirPressure();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private sealed record Occurrence(ImportedSection Section, string Value);

    /// <summary>Distinct model references in one string, preserving their first spelling and order.</summary>
    public static IReadOnlyList<string> FindModels(string text) =>
        Distinct(ModelCode().Matches(text).Cast<Match>().Select(m => m.Value), VariableCatalog.Model);

    /// <summary>Collects and safely applies model, supply-voltage and air-pressure variables to a structured import.</summary>
    public static void Apply(ImportedDocument document)
    {
        var modelOccurrences = Collect(document, ModelCode());
        var powerOccurrences = Collect(document, SupplyVoltage(), (text, match) => !IsDcVoltage(text, match));
        var airOccurrences = Collect(document, AirPressure());
        var modelValues = Distinct(modelOccurrences.Select(o => o.Value), VariableCatalog.Model);
        var modelVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < modelValues.Count; i++)
        {
            var variable = modelValues.Count == 1 ? VariableCatalog.Model : $"參照型號{i + 1}";
            document.Models.Add(new ImportedModelReference(modelValues[i], variable));
            modelVariables[modelValues[i]] = variable;
        }

        if (modelVariables.Count > 0)
            Map(document, (text, section) => ModelCode().Replace(text, match =>
            {
                var original = modelValues.First(v => SameValue(VariableCatalog.Model, v, match.Value));
                var variable = modelVariables[original];
                document.Replacements.Add(new VariableReplacement(section.Title, match.Value, variable));
                return "{" + variable + "}";
            }));

        ApplyProfileValue(document, powerOccurrences, SupplyVoltage(), "電源", "variable.power.multiple", "電源規格", "電氣圖或技術規格書",
            (text, match) => !IsDcVoltage(text, match));
        ApplyProfileValue(document, airOccurrences, AirPressure(), "氣壓", "variable.air-pressure.multiple", "氣壓值", "氣路圖或技術規格書");
    }

    private static void ApplyProfileValue(ImportedDocument document, IReadOnlyList<Occurrence> occurrences, Regex pattern,
        string variable, string findingCode, string displayName, string evidence, Func<string, Match, bool>? accept = null)
    {
        var values = Distinct(occurrences.Select(o => o.Value), variable);
        if (values.Count == 0)
            return;
        document.DetectedValues[variable] = values;

        if (values.Count == 1)
        {
            Map(document, (text, section) => pattern.Replace(text, match =>
            {
                if (accept is not null && !accept(text, match))
                    return match.Value;
                document.Replacements.Add(new VariableReplacement(section.Title, match.Value, variable));
                return "{" + variable + "}";
            }));
            return;
        }

        var listed = string.Join("、", values.Select(v => $"「{v}」"));
        foreach (var section in occurrences.Select(o => o.Section).Distinct())
        {
            var message = $"整份參照手冊出現多個{displayName}：{listed}。無法僅依手冊文字判定各值的用途，請依{evidence}核對後填寫。";
            section.Blocks.Insert(0, new NoticeBlock { Level = NoticeLevel.Caution, Text = "【待確認】" + message });
            document.Findings.Add(new ImportFinding(findingCode, section.Title, message));
        }
    }

    private static List<Occurrence> Collect(ImportedDocument document, Regex pattern, Func<string, Match, bool>? accept = null)
    {
        var result = new List<Occurrence>();
        foreach (var section in document.AllSections())
            foreach (var text in MappableTexts(section))
                foreach (Match match in pattern.Matches(text))
                    if (accept is null || accept(text, match))
                        result.Add(new Occurrence(section, match.Value.Trim()));
        return result;
    }

    private static IEnumerable<string> MappableTexts(ImportedSection section)
    {
        yield return section.Title;
        foreach (var block in section.Blocks)
        {
            if (section.Type == ModuleType.Bom && block is TableBlock)
                continue;
            if (block is ScreenBlock screen)
            {
                if (screen.Caption is not null)
                    yield return screen.Caption;
                foreach (var element in screen.Elements)
                {
                    if (element.Group is not null)
                        yield return element.Group;
                    yield return element.Description;
                }
                continue;
            }
            foreach (var text in block.Texts())
                yield return text;
        }
    }

    private static void Map(ImportedDocument document, Func<string, ImportedSection, string> map)
    {
        foreach (var section in document.AllSections())
        {
            foreach (var block in section.Blocks)
            {
                if (section.Type == ModuleType.Bom && block is TableBlock)
                    continue;
                block.MapTexts(text => map(text, section));
            }
            section.Title = map(section.Title, section);
        }
    }

    private static List<string> Distinct(IEnumerable<string> values, string variable)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values.Select(v => v.Trim()))
            if (seen.Add(ValueKey(variable, value)))
                result.Add(value);
        return result;
    }

    private static bool SameValue(string variable, string left, string right) =>
        string.Equals(ValueKey(variable, left), ValueKey(variable, right), StringComparison.OrdinalIgnoreCase);

    private static string ValueKey(string variable, string value)
    {
        var key = Spaces().Replace(value, "").ToUpperInvariant()
            .Replace('（', '(').Replace('）', ')').Replace('／', '/')
            .Replace('线', '線').Replace('单', '單');
        return variable == "電源" ? key.Replace("AC", "", StringComparison.Ordinal) : key;
    }

    private static bool IsDcVoltage(string text, Match match)
    {
        var prefix = text[..match.Index];
        return Regex.IsMatch(prefix, @"DC\s*[-:：]?\s*$", RegexOptions.IgnoreCase);
    }
}
