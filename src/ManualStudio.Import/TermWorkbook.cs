using ClosedXML.Excel;
using ManualStudio.Core.Model;

namespace ManualStudio.Import;

/// <summary>Term base as a spreadsheet, for bulk editing by translators.</summary>
public static class TermWorkbook
{
    private static readonly string[] Headers =
    [
        "原文（台灣繁體）", "別名（頓號分隔）", "English", "ไทย", "Tiếng Việt", "不翻譯（是/否）",
        "說明（台灣繁體）", "Definition (English)", "คำอธิบาย (ไทย)", "Giải thích (Tiếng Việt)", "備註",
    ];

    public static void Write(string path, IReadOnlyList<Term> terms)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("術語庫");
        for (var c = 0; c < Headers.Length; c++)
            sheet.Cell(1, c + 1).Value = Headers[c];
        sheet.Row(1).Style.Font.Bold = true;
        sheet.Row(1).Style.Fill.BackgroundColor = XLColor.FromHtml("#D9E2F3");
        var r = 2;
        foreach (var term in terms)
        {
            object?[] values =
            [
                term.Source, string.Join("、", term.Aliases),
                term.Translations.GetValueOrDefault(TermLanguages.English), term.Translations.GetValueOrDefault(TermLanguages.Thai),
                term.Translations.GetValueOrDefault(TermLanguages.Vietnamese), term.DoNotTranslate ? "是" : "否",
                term.Definitions.GetValueOrDefault(ManualLanguages.Source), term.Definitions.GetValueOrDefault(TermLanguages.English),
                term.Definitions.GetValueOrDefault(TermLanguages.Thai), term.Definitions.GetValueOrDefault(TermLanguages.Vietnamese),
                term.Notes,
            ];
            for (var c = 0; c < values.Length; c++)
                sheet.Cell(r, c + 1).Value = values[c]?.ToString() ?? "";
            r++;
        }
        sheet.Columns(1, 6).Width = 18;
        sheet.Columns(7, 11).Width = 40;
        sheet.SheetView.FreezeRows(1);
        workbook.SaveAs(path);
    }

    public static IReadOnlyList<Term> Read(string path)
    {
        using var workbook = new XLWorkbook(path);
        var sheet = workbook.Worksheets.First();
        if (sheet.Cell(1, 1).GetString() != Headers[0])
            throw new InvalidDataException("这不是由本软件导出的术语表（第一列应为「原文（台灣繁體）」）。");
        var terms = new List<Term>();
        var last = sheet.LastRowUsed()?.RowNumber() ?? 1;
        for (var r = 2; r <= last; r++)
        {
            string Cell(int c) => sheet.Cell(r, c).GetString().Trim();
            if (Cell(1).Length == 0)
                continue;
            var term = new Term
            {
                Source = Cell(1),
                Aliases = Cell(2).Split(['、', ',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                DoNotTranslate = Cell(6) is "是" or "Y" or "y" or "yes" or "TRUE" or "true",
                Notes = Cell(11).Length > 0 ? Cell(11) : null,
            };
            foreach (var (column, language) in new[] { (3, TermLanguages.English), (4, TermLanguages.Thai), (5, TermLanguages.Vietnamese) })
                if (Cell(column).Length > 0)
                    term.Translations[language] = Cell(column);
            foreach (var (column, language) in new[] { (7, ManualLanguages.Source), (8, TermLanguages.English), (9, TermLanguages.Thai), (10, TermLanguages.Vietnamese) })
                if (Cell(column).Length > 0)
                    term.Definitions[language] = Cell(column);
            terms.Add(term);
        }
        return terms;
    }
}
