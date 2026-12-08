using ClosedXML.Excel;

namespace ManualStudio.Import;

public sealed record BomTable(string Sheet, IReadOnlyList<string> Header, IReadOnlyList<IReadOnlyList<string>> Rows)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public string? SourceName { get; init; }
}

/// <summary>Reads a BOM exported from the ERP as .xlsx: finds the header row by its column names and keeps code, description, quantity and unit.</summary>
public static class BomImporter
{
    private static readonly string[] CodeHeaders = ["元件編碼", "元件编码", "料號", "料号", "品號", "品号", "物料編碼", "物料编码", "零件編號", "零件编号", "Part No", "PartNo", "Item No", "P/N"];
    private static readonly string[] DescriptionHeaders = ["物件說明", "物件说明", "品名規格", "品名规格", "品名", "規格", "规格", "描述", "名稱", "名称", "說明", "说明", "Description", "Desc"];
    private static readonly string[] QuantityHeaders = ["數量", "数量", "用量", "Qty", "QTY", "Quantity"];
    private static readonly string[] UnitHeaders = ["單位", "单位", "Unit", "UOM", "Un"];

    public static IReadOnlyList<string> Sheets(string path)
    {
        ValidateWorkbookFile(path);
        using var book = new XLWorkbook(path);
        return book.Worksheets.Where(s => s.RangeUsed() != null).Select(s => s.Name).ToList();
    }

    public static BomTable Read(string path, string? sheetName = null) => ReadTables(path, sheetName, false, out _)[0];

    public static IReadOnlyList<BomTable> ReadWorkbook(string path) => ReadTables(path, null, true, out _);

    /// <summary>Reads all BOM sheets and also returns non-empty sheets whose header was not recognized, in one file open.</summary>
    public static (IReadOnlyList<BomTable> Tables, IReadOnlyList<string> SkippedSheets) ReadWorkbookWithSummary(string path)
    {
        var tables = ReadTables(path, null, true, out var nonEmptySheets);
        var recognized = tables.Select(t => t.Sheet).ToHashSet(StringComparer.Ordinal);
        var skipped = nonEmptySheets.Where(s => !recognized.Contains(s)).ToList();
        return (tables, skipped);
    }

    private static void ValidateWorkbookFile(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > 100L * 1024 * 1024)
            throw new InvalidDataException($"BOM 文件超过 100 MB（{info.Length / 1024 / 1024:N0} MB），请先拆分或导出为 CSV 后再导入。");
        Word.WordDocumentReader.ValidatePackage(path, maxExpandedBytes: 512L * 1024 * 1024);
    }

    private static IReadOnlyList<BomTable> ReadTables(string path, string? sheetName, bool readAll, out List<string> nonEmptySheets)
    {
        ValidateWorkbookFile(path);
        nonEmptySheets = [];
        using var workbook = new XLWorkbook(path);
        var tables = new List<BomTable>();
        foreach (var sheet in workbook.Worksheets)
        {
            if (sheetName is not null && sheet.Name != sheetName) continue;
            var used = sheet.RangeUsed();
            if (used is null)
                continue;
            nonEmptySheets.Add(sheet.Name);
            foreach (var row in used.Rows().Take(30))
            {
                var cells = row.Cells().Select(c => (Column: c.Address.ColumnNumber, Text: c.GetFormattedString().Trim())).ToList();
                var code = Find(cells, CodeHeaders);
                var description = Find(cells, DescriptionHeaders);
                if (code is null || description is null)
                    continue;

                var columns = new List<(string Name, int Column)> { ("元件編碼", code.Value), ("物件說明", description.Value) };
                if (Find(cells, QuantityHeaders) is int quantity)
                    columns.Add(("數量", quantity));
                if (Find(cells, UnitHeaders) is int unit)
                    columns.Add(("單位", unit));

                var rows = new List<IReadOnlyList<string>>();
                var warnings = new List<string>();
                // A single formatted cell far below the table would otherwise be scanned cell by cell for a million rows.
                var lastRow = Math.Min(used.LastRow().RowNumber(), row.RowNumber() + 20_000);
                for (var r = row.RowNumber() + 1; r <= lastRow; r++)
                {
                    var values = columns.Select(c => sheet.Cell(r, c.Column).GetFormattedString().Trim()).ToList();
                    if (values.Any(v => v.Length > 0))
                    {
                        if (MatchesHeader(values[0], CodeHeaders) && MatchesHeader(values[1], DescriptionHeaders)) continue;
                        if (values[0].Length == 0) warnings.Add($"工作表「{sheet.Name}」第 {r} 行有内容但缺料号，请核对。");
                        rows.Add(values);
                    }
                }
                if (used.LastRow().RowNumber() > lastRow) throw new InvalidDataException("清单超过20000行，请拆分后导入，尚未写入手册。");
                tables.Add(new BomTable(sheet.Name, columns.Select(c => c.Name).ToList(), rows) { Warnings = warnings, SourceName = Path.GetFileName(path) });
                if (!readAll) return tables;
                break;
            }
        }
        if (tables.Count == 0)
            throw new InvalidDataException($"找不到 BOM 表头。需要有料号列（{string.Join("、", CodeHeaders.Take(6))}…）和说明列（{string.Join("、", DescriptionHeaders.Take(6))}…）。");
        return tables;
    }

    private static bool MatchesHeader(string text, string[] names)
    {
        var normalized = text.Replace(" ", "");
        return names.Any(n => string.Equals(normalized, n.Replace(" ", ""), StringComparison.OrdinalIgnoreCase));
    }

    private static int? Find(IEnumerable<(int Column, string Text)> cells, string[] names) =>
        cells.FirstOrDefault(c => MatchesHeader(c.Text, names)) is { Text.Length: > 0 } hit
            ? hit.Column
            : null;

    /// <summary>Assembly names from rows such as "TRAY收放板機-機架機構R" → "機架機構R".</summary>
    public static IReadOnlyList<string> Mechanisms(BomTable table) =>
        table.Rows
            .Select(r => r.Count > 1 ? r[1] : "")
            .Where(d => d.Contains("機構") || d.Contains("机构"))
            .Select(d => d.Split(['-', '_', '－']).Last().Trim().TrimStart('●').Trim())
            .Where(d => d.Length is > 1 and <= 30)
            .Distinct()
            .ToList();
}
