using System.Text;
using ClosedXML.Excel;
using ManualStudio.Core.Content;
using ManualStudio.Import.Word;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace ManualStudio.Import;

/// <summary>
/// Plain text of a reference document for the AI: spec (docx/doc/pdf), PLC comments and alarm lists (csv/txt/xlsx).
/// Table rows become "a | b | c" lines with empty cells dropped, which keeps exported CSVs short.
/// </summary>
public static class DocumentText
{
    public static IReadOnlyList<string> TextExtensions { get; } = [".txt", ".csv", ".tsv", ".xlsx", ".xlsm", ".docx", ".doc", ".pdf"];
    public static IReadOnlyList<string> ImageExtensions { get; } = [".png", ".jpg", ".jpeg", ".bmp", ".gif"];
    private const int MaxSpreadsheetRows = 20_000;

    static DocumentText() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static string Extract(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (!TextExtensions.Contains(extension))
            throw new InvalidDataException(
                $"不支持的文件类型：{extension}。支持 {string.Join(" ", TextExtensions.Concat(ImageExtensions))}。");
        // Bound memory before any parser reads the whole file; the individual readers have their own tighter limits.
        var info = new FileInfo(path);
        if (info.Length > 300L * 1024 * 1024)
            throw new InvalidDataException($"文件超过 300 MB（{info.Length / 1024 / 1024:N0} MB），请先压缩或拆分后再导入。");
        return extension switch
        {
            ".txt" => Normalize(Decode(File.ReadAllBytes(path))),
            ".csv" or ".tsv" => Rows(Decode(File.ReadAllBytes(path))),
            ".xlsx" or ".xlsm" => Workbook(path),
            ".docx" or ".doc" => Word(path),
            _ => Pdf(path),
        };
    }

    /// <summary>OCR result of a picture (e.g. a timing chart) as lines in reading order.</summary>
    public static string FromOcr(IReadOnlyList<OcrText> texts)
    {
        static double Middle(OcrText t) => t.Box.Y + t.Box.Height / 2.0;
        var lines = new List<List<OcrText>>();
        foreach (var text in texts.OrderBy(Middle))
        {
            var line = lines.LastOrDefault();
            if (line is not null && Math.Abs(Middle(line[0]) - Middle(text)) <= Math.Max(line[0].Box.Height, text.Box.Height) / 2.0)
                line.Add(text);
            else
                lines.Add([text]);
        }
        return string.Join("\n", lines.Select(l => string.Join("  ", l.OrderBy(t => t.Box.X).Select(t => t.Text))));
    }

    /// <summary>
    /// Decodes text files from Chinese Windows tools: BOM, then strict UTF-8, otherwise GB18030 or Big5, whichever yields
    /// more common characters (GP-Pro EX and GX Works export in the system code page).
    /// </summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes is [0xEF, 0xBB, 0xBF, ..])
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        // UTF-32 first: its BOM starts with the UTF-16 one, so checking UTF-16 first would decode it as garbage \0 text.
        if (bytes is [0xFF, 0xFE, 0x00, 0x00, ..])
            return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        if (bytes is [0x00, 0x00, 0xFE, 0xFF, ..])
            return new UTF32Encoding(bigEndian: true, byteOrderMark: false).GetString(bytes, 4, bytes.Length - 4);
        if (bytes is [0xFF, 0xFE, ..])
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes is [0xFE, 0xFF, ..])
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
        }
        var candidates = new[] { Encoding.GetEncoding("GB18030"), Encoding.GetEncoding("big5") }
            .Select(e => e.GetString(bytes))
            .ToList();
        return candidates.MaxBy(Score)!;
    }

    // Frequent characters in both scripts. A wrong code page turns them into rare characters, kana or private-use symbols.
    private const string Common =
        "的一是不了在有中人大上為为和到以時时要出會会可也對对能而得於于下自之過过後后作用行所然種种事成方多經经如都同現现當当動动面起定分還还進进" +
        "部其主理本前開开因只從从實实無无力與与長长把機机第此已工使明性全點点正業业外將将間间由問问最重物應应向文相見见被等產产或新加合回特內内" +
        "信表化給给位次度常先通原提立及比員员解名處处各入條条平系氣气更別别變变何電电數数安少報报結结反目量再建接必場场件計计管期直指形設设式記记" +
        "品類类求據据程邊边該该交規规取格確确今每車车極极快準准始存未單单具流備备連连調调算質质集需價价級级整況况請请示線线器照須须增寫写稱称" +
        "包查易除裝装顯显標标圖图首另較较注考選选列推參参構构半節节案致護护驗验項项故按緊紧供效續续型料終终止細细值速否狀状率錯错試试預预送" +
        "急危適适初源待置排停層层範范異异判檢检差配修擇择鍵键燈灯畫画警復复歸归啟启馬马達达缸感測测盤盘軸轴伺服位置輸输出入訊讯號号";

    private static double Score(string text)
    {
        int cjk = 0, common = 0, odd = 0;
        foreach (var c in text)
        {
            if (c is >= '一' and <= '鿿')
            {
                cjk++;
                if (Common.Contains(c))
                    common++;
            }
            else if (c is '�' or >= '' and <= '' or >= '぀' and <= 'ヿ' or >= '㐀' and <= '䶿')
            {
                odd++;
            }
        }
        return cjk == 0 ? -odd : (common - odd) / (double)(cjk + odd);
    }

    private static string Normalize(string text) =>
        string.Join("\n", text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.TrimEnd()))
            .Trim();

    /// <summary>CSV or tab-separated text (with quoted cells) as compact rows.</summary>
    private static string Rows(string text) => JoinRows(ParseRows(text));

    /// <summary>
    /// Cells of a table file: CSV, tab-separated text (any of the encodings <see cref="Decode"/> handles) or the first
    /// non-empty worksheet of a workbook. Empty cells are kept so columns line up.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> Table(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > 100L * 1024 * 1024)
            throw new InvalidDataException($"表格文件超过 100 MB（{info.Length / 1024 / 1024:N0} MB），请先拆分后再导入。");
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".xlsx" or ".xlsm":
                WordDocumentReader.ValidatePackage(path, maxExpandedBytes: 512L * 1024 * 1024);
                using (var workbook = new XLWorkbook(path))
                {
                    var used = workbook.Worksheets.Select(w => w.RangeUsed()).FirstOrDefault(r => r is not null);
                    if (used is null)
                        return [];
                    if (used.RowCount() > MaxSpreadsheetRows)
                        throw new InvalidDataException($"表格超过 {MaxSpreadsheetRows:N0} 行上限，请拆分后再导入。");
                    return used.Rows()
                        .Select(r => (IReadOnlyList<string>)r.Cells(1, used.ColumnCount()).Select(c => c.GetFormattedString().Trim()).ToList())
                        .ToList();
                }
            case ".csv" or ".tsv" or ".txt":
                return ParseRows(Decode(File.ReadAllBytes(path)))
                    .Select(r => (IReadOnlyList<string>)r.Select(c => c.Trim()).ToList())
                    .Where(r => r.Any(c => c.Length > 0))
                    .ToList();
            case var other:
                throw new InvalidDataException($"不支持的文件类型：{other}。请使用 .csv、.txt 或 .xlsx。");
        }
    }

    private static List<List<string>> ParseRows(string text)
    {
        var lines = Normalize(text).Split('\n');
        var separator = lines.Take(20).Sum(l => l.Count(c => c == '\t')) > lines.Take(20).Sum(l => l.Count(c => c == ',')) ? '\t' : ',';
        var rows = new List<List<string>>();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var body = string.Join("\n", lines);
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < body.Length && body[i + 1] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else if (c == '"')
                    quoted = false;
                else
                    cell.Append(c == '\n' ? ' ' : c);
            }
            else if (c == '"' && cell.Length == 0)
                quoted = true;
            else if (c == separator)
            {
                cells.Add(cell.ToString());
                cell.Clear();
            }
            else if (c == '\n')
            {
                cells.Add(cell.ToString());
                cell.Clear();
                rows.Add(cells);
                cells = [];
            }
            else
                cell.Append(c);
        }
        cells.Add(cell.ToString());
        rows.Add(cells);
        return rows;
    }

    private static string JoinRows(IEnumerable<IEnumerable<string>> rows) =>
        string.Join("\n", rows
            .Select(r => string.Join(" | ", r.Select(c => c.Trim()).Where(c => c.Length > 0)))
            .Where(l => l.Length > 0));

    private static string Workbook(string path)
    {
        WordDocumentReader.ValidatePackage(path, maxExpandedBytes: 512L * 1024 * 1024);
        using var workbook = new XLWorkbook(path);
        var text = new StringBuilder();
        foreach (var sheet in workbook.Worksheets)
        {
            var used = sheet.RangeUsed();
            if (used is null)
                continue;
            if (used.RowCount() > MaxSpreadsheetRows)
                throw new InvalidDataException($"工作表「{sheet.Name}」超过 {MaxSpreadsheetRows:N0} 行上限，请拆分后再导入。");
            if (workbook.Worksheets.Count > 1)
                text.Append("## ").Append(sheet.Name).Append('\n');
            text.Append(JoinRows(used.Rows().Select(r => r.Cells().Select(c => c.GetFormattedString())))).Append("\n\n");
        }
        return text.ToString().Trim();
    }

    private static string Word(string path)
    {
        var text = new StringBuilder();
        foreach (var element in WordDocumentReader.Read(path))
        {
            switch (element)
            {
                case DocParagraph { IsToc: false } paragraph when paragraph.Text.Trim().Length > 0:
                    if (paragraph.HeadingLevel is { } level)
                        text.Append(new string('#', Math.Min(level, 4) + 1)).Append(' ');
                    else if (paragraph.IsListItem)
                        text.Append("- ");
                    text.Append(paragraph.Text.Trim()).Append('\n');
                    break;
                case DocTable table:
                    text.Append(JoinRows(table.Rows)).Append('\n');
                    break;
                case DocImage:
                    text.Append("[圖片]\n");
                    break;
            }
        }
        return text.ToString().Trim();
    }

    private const int MaxPdfPages = 500;

    private static string Pdf(string path)
    {
        using var document = PdfDocument.Open(path);
        if (document.NumberOfPages > MaxPdfPages)
            throw new InvalidDataException($"PDF 有 {document.NumberOfPages} 页，超过 {MaxPdfPages} 页上限；请拆分后再导入。");
        var text = new StringBuilder();
        foreach (var page in document.GetPages())
        {
            string pageText;
            try
            {
                pageText = ContentOrderTextExtractor.GetText(page);
            }
            catch (Exception)
            {
                pageText = page.Text;
            }
            text.Append(Normalize(pageText)).Append("\n\n");
        }
        var result = text.ToString().Trim();
        if (result.Length == 0)
            throw new InvalidDataException("这个 PDF 没有文字层（可能是扫描件）。请把页面截图后作为图片上传，由 OCR 识别。");
        return result;
    }
}
