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

    private static readonly HashSet<string> NonModelPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ISO", "IEC", "CNS", "DIN", "JIS", "ANSI", "IEEE", "SEMI", "ROHS", "REACH",
        "NFPA", "NEMA", "ASTM",
        "ALM", "ERR", "WAR", "WARN", "MSG",
        "USB", "TCP", "UDP", "COM", "CAN", "LED", "LCD", "PLC", "HMI", "CPU",
        "HDMI", "DVI", "GPIO", "UART", "MODBUS",
    };

    /// <summary>True when a code looks like an industry standard, alarm code or interface tag rather than a machine model.</summary>
    public static bool IsNonModelCode(string value)
    {
        var dash = value.IndexOfAny(['-', '－']);
        return dash > 0 && NonModelPrefixes.Contains(value[..dash]);
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9\-])(?:(?:3|三|單|单|1)\s*相(?:\s*(?:3|4|5|三|四|五)\s*[線线])?\s*)?(?:AC\s*)?(?:110|200|220|230|380|400|415|440)\s*V(?:AC)?(?:\s*/?\s*\d{2}(?:\s*[/／]\s*\d{2})?\s*H[Zz])?(?!\s*DC\b)", RegexOptions.IgnoreCase)]
    private static partial Regex SupplyVoltage();

    // Captures single values (0.5 MPa) as well as range/tolerance specs (0.4~0.6 MPa, 0.4-0.6 MPa, 0.5±0.05 MPa) as one unit.
    // Restrict hyphen ranges to decimal lower bounds so numbered prefixes like "2-0.5 MPa" do not absorb the item number.
    [GeneratedRegex(@"(?<![\d.])(?:(?:\d+(?:\.\d+)?\s*[~～–—±]|\d+\.\d+\s*\-)\s*)?\d+(?:\.\d+)?\s*MPa", RegexOptions.IgnoreCase)]
    private static partial Regex AirPressure();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private sealed record Occurrence(ImportedSection Section, string Value);

    /// <summary>Distinct model references in one string, preserving their first spelling and order.</summary>
    public static IReadOnlyList<string> FindModels(string text) =>
        Distinct(ModelCode().Matches(text).Cast<Match>().Select(m => m.Value).Where(v => !IsNonModelCode(v)), VariableCatalog.Model);

    /// <summary>The machine values a reference manual can disagree on: supply, air pressure and model references.</summary>
    public enum Kind { Power, Air, Model }

    public static string VariableOf(Kind kind) => kind switch
    {
        Kind.Power => "電源",
        Kind.Air => "氣壓",
        _ => VariableCatalog.Model,
    };

    private static Regex PatternOf(Kind kind) => kind switch
    {
        Kind.Power => SupplyVoltage(),
        Kind.Air => AirPressure(),
        _ => ModelCode(),
    };

    /// <summary>Spellings of one kind in a text (DC voltages and standard/alarm codes excluded), in order of appearance.</summary>
    public static IReadOnlyList<string> FindValues(Kind kind, string text) =>
        PatternOf(kind).Matches(text).Cast<Match>()
            .Where(m => AcceptMatch(kind, text, m))
            .Select(m => m.Value.Trim()).ToList();

    /// <summary>Spellings that mean the same value (AC220V, 220 V, 220v) share a key.</summary>
    public static string KeyOf(Kind kind, string value) => ValueKey(VariableOf(kind), value);

    /// <summary>Replaces the values for which <paramref name="pick"/> is true (given the key) with the kind's variable.</summary>
    public static string ReplaceValues(Kind kind, string text, Func<string, bool> pick) =>
        PatternOf(kind).Replace(text, match =>
            AcceptMatch(kind, text, match) && pick(KeyOf(kind, match.Value.Trim()))
                ? "{" + VariableOf(kind) + "}" : match.Value);

    private static bool AcceptMatch(Kind kind, string text, Match match) => kind switch
    {
        Kind.Power => !IsDcVoltage(text, match),
        Kind.Model => !IsNonModelCode(match.Value),
        _ => true,
    };

    /// <summary>The 【待確認】 notice that the import puts into every section naming one of several values of this kind.</summary>
    public static bool IsConflictNotice(Kind kind, Block block) =>
        block is NoticeBlock notice && kind switch
        {
            Kind.Power => notice.Text.StartsWith("【待確認】整份參照手冊出現多個電源規格", StringComparison.Ordinal),
            Kind.Air => notice.Text.StartsWith("【待確認】整份參照手冊出現多個氣壓值", StringComparison.Ordinal),
            _ => false,
        };

    /// <summary>Collects and safely applies model, supply-voltage and air-pressure variables to a structured import.</summary>
    public static void Apply(ImportedDocument document)
    {
        var modelOccurrences = Collect(document, ModelCode(), (_, match) => !IsNonModelCode(match.Value));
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
                if (IsNonModelCode(match.Value))
                    return match.Value;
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
        if (variable == "氣壓")
            key = key.Replace('～', '~').Replace('-', '~').Replace('–', '~').Replace('—', '~');
        return variable == "電源" ? key.Replace("AC", "", StringComparison.Ordinal) : key;
    }

    private static bool IsDcVoltage(string text, Match match)
    {
        var prefix = text[..match.Index];
        if (Regex.IsMatch(prefix, @"DC\s*[-:：]?\s*$", RegexOptions.IgnoreCase))
            return true;
        var after = text[(match.Index + match.Length)..];
        return Regex.IsMatch(after, @"^\s*DC(?![A-Za-z])", RegexOptions.IgnoreCase);
    }
}
