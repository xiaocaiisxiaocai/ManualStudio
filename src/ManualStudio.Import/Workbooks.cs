using ClosedXML.Excel;
using ManualStudio.Core.Model;

namespace ManualStudio.Import;

/// <summary>One sentence in a translation review workbook.</summary>
public sealed record ReviewRow(string Key, string Location, string Source, string? Reference, string Text, string Status);

/// <summary>
/// Excel round trip for native-speaker review: reviewers edit the translation column and set the status to 已審核.
/// The key column ties each row back to its source sentence.
/// </summary>
public static class TranslationWorkbook
{
    public const string Reviewed = "已審核";
    public const string Draft = "機器翻譯";
    public const string Untranslated = "未翻譯";
    private const int HeaderRow = 3;

    public static void Write(string path, string language, IReadOnlyList<ReviewRow> rows)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("審核");
        sheet.Cell(1, 1).Value = "ManualStudio 翻譯審核";
        sheet.Cell(1, 2).Value = language;
        sheet.Cell(1, 3).Value = ManualLanguages.NameOf(language);
        sheet.Cell(2, 1).Value = $"請直接修改「譯文」欄；確認無誤後把「狀態」改為「{Reviewed}」。請勿修改「編號」與「原文」欄。";
        sheet.Range(2, 1, 2, 6).Merge();

        string[] headers = ["編號", "位置", "原文（台灣繁體）", "英文參考", $"譯文（{ManualLanguages.NameOf(language)}）", "狀態"];
        for (var c = 0; c < headers.Length; c++)
            sheet.Cell(HeaderRow, c + 1).Value = headers[c];
        sheet.Row(HeaderRow).Style.Font.Bold = true;
        sheet.Row(HeaderRow).Style.Fill.BackgroundColor = XLColor.FromHtml("#D9E2F3");

        var r = HeaderRow + 1;
        foreach (var row in rows)
        {
            sheet.Cell(r, 1).Value = row.Key;
            sheet.Cell(r, 2).Value = row.Location;
            sheet.Cell(r, 3).Value = row.Source;
            sheet.Cell(r, 4).Value = row.Reference ?? "";
            sheet.Cell(r, 5).Value = row.Text;
            sheet.Cell(r, 6).Value = row.Status;
            if (row.Status != Reviewed)
                sheet.Cell(r, 5).Style.Fill.BackgroundColor = XLColor.FromHtml(row.Text.Length == 0 ? "#F8CBAD" : "#FFF2CC");
            r++;
        }

        sheet.Column(1).Width = 12;
        sheet.Column(2).Width = 22;
        sheet.Columns(3, 5).Width = 48;
        sheet.Column(6).Width = 12;
        sheet.Range(HeaderRow + 1, 2, Math.Max(HeaderRow + 1, r - 1), 5).Style.Alignment.WrapText = true;
        sheet.Range(HeaderRow + 1, 1, Math.Max(HeaderRow + 1, r - 1), 6).Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
        sheet.SheetView.FreezeRows(HeaderRow);
        if (rows.Count > 0)
            sheet.Range(HeaderRow + 1, 6, r - 1, 6).CreateDataValidation().List($"\"{Draft},{Reviewed}\"", true);
        workbook.SaveAs(path);
    }

    public static (string Language, IReadOnlyList<ReviewRow> Rows) Read(string path)
    {
        using var workbook = new XLWorkbook(path);
        var sheet = workbook.Worksheets.First();
        if (sheet.Cell(1, 1).GetString() != "ManualStudio 翻譯審核")
            throw new InvalidDataException("这不是由本软件导出的翻译审核表。");
        var language = sheet.Cell(1, 2).GetString();
        var rows = new List<ReviewRow>();
        var last = sheet.LastRowUsed()?.RowNumber() ?? HeaderRow;
        for (var r = HeaderRow + 1; r <= last; r++)
        {
            var key = sheet.Cell(r, 1).GetString().Trim();
            if (key.Length == 0)
                continue;
            rows.Add(new ReviewRow(key, sheet.Cell(r, 2).GetString(), sheet.Cell(r, 3).GetString(), sheet.Cell(r, 4).GetString(),
                sheet.Cell(r, 5).GetString().Trim(), sheet.Cell(r, 6).GetString().Trim()));
        }
        return (language, rows);
    }
}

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
                term.Translations.GetValueOrDefault(ManualLanguages.English), term.Translations.GetValueOrDefault(ManualLanguages.Thai),
                term.Translations.GetValueOrDefault(ManualLanguages.Vietnamese), term.DoNotTranslate ? "是" : "否",
                term.Definitions.GetValueOrDefault(ManualLanguages.Source), term.Definitions.GetValueOrDefault(ManualLanguages.English),
                term.Definitions.GetValueOrDefault(ManualLanguages.Thai), term.Definitions.GetValueOrDefault(ManualLanguages.Vietnamese),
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
            foreach (var (column, language) in new[] { (3, ManualLanguages.English), (4, ManualLanguages.Thai), (5, ManualLanguages.Vietnamese) })
                if (Cell(column).Length > 0)
                    term.Translations[language] = Cell(column);
            foreach (var (column, language) in new[] { (7, ManualLanguages.Source), (8, ManualLanguages.English), (9, ManualLanguages.Thai), (10, ManualLanguages.Vietnamese) })
                if (Cell(column).Length > 0)
                    term.Definitions[language] = Cell(column);
            terms.Add(term);
        }
        return terms;
    }
}
