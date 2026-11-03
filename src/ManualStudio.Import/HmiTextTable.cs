using ManualStudio.Language;

namespace ManualStudio.Import;

/// <summary>One HMI text in the languages the screen can show.</summary>
public sealed record HmiText(string ZhTw, string? ZhCn, string? En);

/// <param name="ZhTwColumn">0-based column of each language, null when the file has none.</param>
public sealed record HmiTextTable(IReadOnlyList<HmiText> Texts, int? ZhTwColumn, int? ZhCnColumn, int? EnColumn, bool HasHeader);

/// <summary>
/// Reads a multilingual text table exported from the HMI software (GP-Pro EX text table, or any CSV/Excel with one column per
/// language). Columns are recognized by their content, not their headers: English is Latin text, Simplified Chinese is the CJK
/// column with the most simplified characters, Traditional Chinese the other one.
/// </summary>
public static class HmiTextTableReader
{
    public static HmiTextTable Read(string path) => FromRows(DocumentText.Table(path));

    public static HmiTextTable FromRows(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        if (rows.Count == 0)
            throw new InvalidDataException("文件中没有内容。");
        var width = rows.Max(r => r.Count);
        var converter = ChineseConverter.Shared;
        var hasHeader = IsHeader(rows[0]);
        var data = rows.Skip(hasHeader ? 1 : 0).ToList();
        var stats = Enumerable.Range(0, width).Select(column =>
        {
            var cells = data.Select(r => column < r.Count ? r[column] : "").Where(c => c.Length > 0 && !IsCode(c)).ToList();
            var cjk = cells.Count(c => c.Any(TextMatching.IsCjk));
            var latin = cells.Count(c => !c.Any(TextMatching.IsCjk) && c.Any(char.IsAsciiLetter));
            var simplified = cells.Count(c => converter.SimplifiedCharacters(c).Count > 0);
            return (Column: column, Cjk: cjk, Latin: latin, Simplified: simplified, Count: cells.Count);
        }).ToList();

        var chinese = stats.Where(s => s.Cjk >= Math.Max(1, s.Count / 2)).ToList();
        int? zhCn = null, zhTw = null;
        if (chinese.Count >= 2)
        {
            var bySimplified = chinese.OrderByDescending(s => s.Simplified / (double)Math.Max(1, s.Cjk)).ThenByDescending(s => s.Cjk).ToList();
            if (bySimplified[0].Simplified > 0)
            {
                zhCn = bySimplified[0].Column;
                zhTw = bySimplified.Skip(1).OrderByDescending(s => s.Cjk).First().Column;
            }
            else
            {
                zhTw = bySimplified[0].Column;
            }
        }
        else if (chinese.Count == 1)
        {
            var only = chinese[0];
            if (only.Simplified > only.Cjk / 5)
                zhCn = only.Column;
            else
                zhTw = only.Column;
        }
        var english = stats.Where(s => s.Latin >= Math.Max(1, s.Count / 2)).OrderByDescending(s => s.Latin).FirstOrDefault();
        int? en = english.Count > 0 ? english.Column : null;
        if (zhTw is null && zhCn is null)
            throw new InvalidDataException("没有找到中文文字列。请确认文件是人机的多语言文字表（每种语言一列）。");

        string? Cell(IReadOnlyList<string> row, int? column) =>
            column is int c && c < row.Count && row[c].Trim().Length > 0 ? row[c].Trim() : null;

        var texts = new List<HmiText>();
        foreach (var row in data)
        {
            var cn = Cell(row, zhCn);
            var tw = Cell(row, zhTw) ?? (cn is null ? null : converter.ToTraditional(cn));
            if (tw is null || !tw.Any(TextMatching.IsCjk))
                continue;
            texts.Add(new HmiText(tw, cn, Cell(row, en)));
        }
        return new HmiTextTable(texts, zhTw, zhCn, en, hasHeader);
    }

    /// <summary>Text IDs, numbers and device addresses are not texts in any language.</summary>
    private static bool IsCode(string cell) => cell.All(c => char.IsAsciiDigit(c) || c is '.' or '-' or '_' or ' ' or '#')
        || (cell.Length <= 8 && cell[0] is 'X' or 'Y' or 'M' or 'D' or 'L' or 'T' or 'C' && cell.Skip(1).All(char.IsAsciiDigit));

    private static readonly string[] HeaderWords =
        ["ID", "No", "編號", "编号", "Table", "Text", "文字", "語言", "语言", "Language", "繁體", "繁体", "簡體", "简体", "中文", "英文"];

    private static bool IsHeader(IReadOnlyList<string> row) =>
        row.Any(c => HeaderWords.Any(w => c.Contains(w, StringComparison.OrdinalIgnoreCase)) && c.Length <= 20)
        && !row.Any(c => c.Length > 1 && c.Any(TextMatching.IsCjk) && !HeaderWords.Any(w => c.Contains(w, StringComparison.OrdinalIgnoreCase)));
}
