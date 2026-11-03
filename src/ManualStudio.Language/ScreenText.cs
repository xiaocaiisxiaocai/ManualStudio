using System.Text.RegularExpressions;
using ManualStudio.Core.Content;

namespace ManualStudio.Language;

/// <summary>Rules for telling real screen labels apart from values and noise in OCR output.</summary>
public static partial class ScreenText
{
    public const double MinScore = 0.6;

    [GeneratedRegex(@"^[\d\s.,:/%+\-–]*(mm|cm|s|ms|pcs|kg|mpa|hz|v|a|°c|℃)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ValueOrUnit();

    [GeneratedRegex(@"^\d{1,4}[/\-.]\d{1,2}[/\-.]\d{1,4}$|^\d{1,2}:\d{2}(:\d{2})?$")]
    private static partial Regex DateOrTime();

    /// <summary>Numbers, units, dates, times, single symbols and low-confidence reads.</summary>
    public static bool IsNoise(OcrText text)
    {
        var normalized = TextMatching.Normalize(text.Text);
        if (text.Score < MinScore || double.IsNaN(text.Score) || normalized.Length == 0)
            return true;
        if (!normalized.Any(c => char.IsLetter(c) || TextMatching.IsCjk(c)))
            return true;
        if (normalized.Length == 1 && !TextMatching.IsCjk(normalized[0]))
            return true;
        return ValueOrUnit().IsMatch(normalized) || DateOrTime().IsMatch(normalized);
    }

    public static bool IsIgnored(string text, IEnumerable<string> ignore)
    {
        var key = TextMatching.Normalize(text);
        return ignore.Any(i => TextMatching.Normalize(i) == key);
    }

    /// <summary>Whether a recognized text corresponds to an element label (equal, contained, or an OCR slip).</summary>
    public static bool SameLabel(string recognized, string label)
    {
        var a = TextMatching.Normalize(recognized);
        var b = TextMatching.Normalize(label);
        if (a.Length == 0 || b.Length == 0)
            return false;
        return a == b || TextMatching.IsLikelySameLabel(a, b) || (Math.Min(a.Length, b.Length) >= 3 && (a.Contains(b) || b.Contains(a)));
    }

    /// <summary>Sorts texts top-to-bottom, then left-to-right within a row (rows are bands of similar Y).</summary>
    public static IReadOnlyList<OcrText> ReadingOrder(IEnumerable<OcrText> texts)
    {
        var list = texts.OrderBy(t => t.Box.CenterY).ToList();
        var rows = new List<List<OcrText>>();
        foreach (var text in list)
        {
            var row = rows.LastOrDefault();
            if (row is not null && Math.Abs(row[0].Box.CenterY - text.Box.CenterY) <= Math.Max(8, row[0].Box.Height / 2))
                row.Add(text);
            else
                rows.Add([text]);
        }
        return rows.SelectMany(r => r.OrderBy(t => t.Box.X)).ToList();
    }
}
