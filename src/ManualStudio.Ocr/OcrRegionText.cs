using System.Globalization;
using System.Text.RegularExpressions;
using ManualStudio.Core.Content;

namespace ManualStudio.Ocr;

/// <summary>Preserve spatial reading order and flag impossible field values without changing OCR's raw text.</summary>
public static class OcrRegionText
{
    public static string Compose(IReadOnlyList<OcrText> readings)
        => string.Join(Environment.NewLine, Lines(readings).Select(row =>
            string.Join(" ", row.OrderBy(r => r.Box.X).Select(r => r.Text))));

    internal static List<List<OcrText>> Lines(IReadOnlyList<OcrText> readings)
    {
        var lines = new List<List<OcrText>>();
        foreach (var item in readings.OrderBy(r => r.Box.Y).ThenBy(r => r.Box.X))
        {
            var center = item.Box.Y + item.Box.Height / 2.0;
            var line = lines.LastOrDefault(row => Math.Abs(row[0].Box.Y + row[0].Box.Height / 2.0 - center)
                <= Math.Min(row[0].Box.Height, item.Box.Height) * 0.5);
            if (line is null) lines.Add([item]);
            else line.Add(item);
        }
        return lines;
    }

    public static string? ValidationWarning(string text)
    {
        foreach (Match match in Regex.Matches(text, @"(?<!\d)(\d{4})[/.-](\d{1,2})[/.-](\d{1,2})(?!\d)"))
        {
            var normalized = $"{match.Groups[1].Value}-{match.Groups[2].Value.PadLeft(2, '0')}-{match.Groups[3].Value.PadLeft(2, '0')}";
            if (!DateTime.TryParseExact(normalized, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                return "⚠ 日期数值不合法，请核对原图（保留 OCR 原文，未自动改写）。";
        }
        foreach (Match match in Regex.Matches(text, @"(?<!\d)(\d{1,2}):(\d{2})(?!\d)"))
            if (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) > 23
                || int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) > 59)
                return "⚠ 时间数值不合法，请核对原图（保留 OCR 原文，未自动改写）。";
        return null;
    }
}
