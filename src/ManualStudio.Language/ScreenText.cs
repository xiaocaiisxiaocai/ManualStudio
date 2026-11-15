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

    /// <summary>
    /// The weekday of the HMI clock, alone or after the date when the whole clock is read as one line:
    /// (Mon), Thu, (星期一), 週五, 26/07/27 (Mon).
    /// </summary>
    [GeneratedRegex(@"[(（]?(mon|tue|wed|thu|fri|sat|sun|星期[一二三四五六日天]|[週周][一二三四五六日])[)）]?$")]
    private static partial Regex Weekday();

    /// <summary>A bare PLC bit address on an I/O monitor (X0, X17, Y12, M100); OCR often reads the 0 as O.</summary>
    [GeneratedRegex(@"^[xym][0-9o]{1,4}$")]
    private static partial Regex PlcAddress();

    /// <summary>Numbers, units, dates, times, weekdays, PLC addresses, single symbols and low-confidence reads.</summary>
    public static bool IsNoise(OcrText text)
    {
        var normalized = TextMatching.Normalize(text.Text);
        if (text.Score < MinScore || double.IsNaN(text.Score) || normalized.Length == 0)
            return true;
        if (!normalized.Any(c => char.IsLetter(c) || TextMatching.IsCjk(c)))
            return true;
        // A lone character is a fragment of a longer word read apart (送, 大): no button is named with one character.
        if (normalized.Length == 1)
            return true;
        var date = Weekday().Replace(normalized, "");
        return ValueOrUnit().IsMatch(normalized) || DateOrTime().IsMatch(normalized) || PlcAddress().IsMatch(normalized)
            || date.Length < normalized.Length && (date.Length == 0 || DateOrTime().IsMatch(date));
    }

    /// <summary>
    /// A Latin-only word printed directly under or over a Chinese label on the same button (確認 / ACK, 上移 / UP): the
    /// English caption of that button, not a button of its own.
    /// </summary>
    public static bool IsSecondaryCaption(OcrText text, IEnumerable<OcrText> others)
    {
        var normalized = TextMatching.Normalize(text.Text);
        if (normalized.Length < 2 || !normalized.All(c => c is >= 'a' and <= 'z'))
            return false;
        var box = text.Box;
        return others.Any(other => !ReferenceEquals(other, text)
            && TextMatching.Normalize(other.Text).Any(TextMatching.IsCjk)
            && Overlap(box.X, box.Width, other.Box.X, other.Box.Width) >= 0.5 * Math.Min(box.Width, other.Box.Width)
            && Gap(box.Y, box.Height, other.Box.Y, other.Box.Height) <= 0.5 * Math.Max(box.Height, other.Box.Height));
    }

    private static int Overlap(int start1, int length1, int start2, int length2) =>
        Math.Min(start1 + length1, start2 + length2) - Math.Max(start1, start2);

    private static int Gap(int start1, int length1, int start2, int length2) =>
        Math.Max(start1, start2) - Math.Min(start1 + length1, start2 + length2);

    /// <summary>
    /// The recognized texts that may be screen labels: no noise, nothing on the ignore list (logo, company name, tabs every
    /// screen shows) and no English caption under a Chinese label. Used for elements, screen matching and proofreading alike.
    /// </summary>
    public static IReadOnlyList<OcrText> LabelTexts(IReadOnlyList<OcrText> texts, IReadOnlyCollection<string>? ignore)
    {
        var kept = texts.Where(t => !IsNoise(t)).ToList();
        return kept.Where(t => (ignore is null || !IsIgnored(t.Text, ignore)) && !IsSecondaryCaption(t, kept)).ToList();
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
