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
    /// <see cref="IsNoise(OcrText)"/> with the other texts of the screen as context: a lone Chinese character is normally a
    /// fragment, but one with an English caption printed on the same button (上 / Up, 下 / Down) is the button's name.
    /// </summary>
    public static bool IsNoise(OcrText text, IReadOnlyList<OcrText> screen) =>
        IsNoise(text) && !IsCaptionedCharacter(text, screen);

    private static bool IsCaptionedCharacter(OcrText text, IReadOnlyList<OcrText> screen)
    {
        var normalized = TextMatching.Normalize(text.Text);
        return normalized.Length == 1 && TextMatching.IsCjk(normalized[0])
            && text.Score >= MinScore && !double.IsNaN(text.Score)
            && screen.Any(other => !ReferenceEquals(other, text) && other.Score >= MinScore && IsSecondaryCaption(other, [text]));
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
        var joined = JoinWrapped(texts);
        var kept = joined.Where(t => !IsNoise(t, joined)).ToList();
        return kept.Where(t => (ignore is null || !IsIgnored(t.Text, ignore)) && !IsSecondaryCaption(t, kept)).ToList();
    }

    /// <summary>
    /// Whether the text ignores a name on the list: equal, or for a long Latin name (a company name) one OCR slip away
    /// (Autumation for Automation).
    /// </summary>
    public static bool IsIgnored(string text, IEnumerable<string> ignore)
    {
        var key = TextMatching.Normalize(text);
        return ignore.Any(i =>
        {
            var other = TextMatching.Normalize(i);
            return other == key
                || other.Length >= 10 && key.Length >= 10 && !other.Any(TextMatching.IsCjk) && !key.Any(TextMatching.IsCjk)
                    && TextMatching.EditSimilarity(other, key) >= 0.9;
        });
    }

    /// <summary>Whether a recognized text corresponds to an element label (equal, contained, or an OCR slip; 检 and 檢 are the same).</summary>
    public static bool SameLabel(string recognized, string label)
    {
        var a = TextMatching.Normalize(recognized);
        var b = TextMatching.Normalize(label);
        if (a.Length == 0 || b.Length == 0)
            return false;
        if (Same(a, b))
            return true;
        // The screen prints Simplified, the manual is Traditional: compare in one script.
        var folded = (TextMatching.Normalize(ChineseConverter.Shared.ToTaiwan(recognized)), TextMatching.Normalize(ChineseConverter.Shared.ToTaiwan(label)));
        return Same(folded.Item1, folded.Item2);

        static bool Same(string x, string y) =>
            x == y || TextMatching.IsLikelySameLabel(x, y) || (Math.Min(x.Length, y.Length) >= 3 && (x.Contains(y) || y.Contains(x)));
    }

    /// <summary>
    /// How alike a recognized text is to a label when OCR dropped or misread a character or two (取抖動蘭閉 for 取板抖動關閉),
    /// 0 when they are not plausibly the same text. Both are compared in Traditional script.
    /// </summary>
    public static double RoughSimilarity(string recognized, string label)
    {
        var a = TextMatching.Normalize(ChineseConverter.Shared.ToTaiwan(recognized));
        var b = TextMatching.Normalize(ChineseConverter.Shared.ToTaiwan(label));
        if (a.Count(TextMatching.IsCjk) < 4 || b.Count(TextMatching.IsCjk) < 4 || !TextMatching.IsLikelySameLabel(a, b, 0.6))
            return 0;
        return TextMatching.EditSimilarity(a, b);
    }

    /// <summary>The on/off word a two-line button prints under its name: 開啟, 關閉, a lone 關, or an OCR slip such as 蘭閉.</summary>
    public static bool IsToggleFragment(string text)
    {
        var normalized = TextMatching.Normalize(text);
        return normalized.Length switch
        {
            1 => "關開关开闭閉启啟".Contains(normalized),
            2 => normalized.Any(c => "閉闭啟启".Contains(c)),
            _ => false,
        };
    }

    /// <summary>
    /// Puts back the on/off word of a button whose caption wrapped onto two lines (掉板檢知 / 關閉): a toggle fragment right
    /// under a label, in the same column, belongs to that label.
    /// </summary>
    public static IReadOnlyList<OcrText> JoinWrapped(IReadOnlyList<OcrText> texts)
    {
        var candidates = texts.Where(t => t.Score >= 0.5 && !double.IsNaN(t.Score)).ToList();
        var parents = candidates.Where(t => !IsToggleFragment(t.Text) && TextMatching.Normalize(t.Text).Count(TextMatching.IsCjk) >= 2).ToList();
        var joined = new Dictionary<OcrText, OcrText>();
        var consumed = new HashSet<OcrText>();
        foreach (var fragment in candidates.Where(t => IsToggleFragment(t.Text)))
        {
            var below = fragment.Box;
            var parent = parents
                .Where(p => !consumed.Contains(p) && p.Box.Y + p.Box.Height / 2 < below.Y
                    && below.Y - (p.Box.Y + p.Box.Height) <= 0.8 * p.Box.Height
                    && Overlap(p.Box.X, p.Box.Width, below.X, below.Width) >= 0.5 * Math.Min(p.Box.Width, below.Width))
                .OrderBy(p => below.Y - (p.Box.Y + p.Box.Height)).FirstOrDefault();
            if (parent is null)
                continue;
            var left = Math.Min(parent.Box.X, below.X);
            var top = Math.Min(parent.Box.Y, below.Y);
            var right = Math.Max(parent.Box.X + parent.Box.Width, below.X + below.Width);
            var bottom = Math.Max(parent.Box.Y + parent.Box.Height, below.Y + below.Height);
            joined[parent] = new OcrText(parent.Text.Trim() + fragment.Text.Trim(), parent.Score, new PixelBox(left, top, right - left, bottom - top));
            consumed.Add(parent);
            consumed.Add(fragment);
        }
        if (joined.Count == 0)
            return texts;
        return texts.Where(t => !consumed.Contains(t) || joined.ContainsKey(t)).Select(t => joined.TryGetValue(t, out var merged) ? merged : t).ToList();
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
