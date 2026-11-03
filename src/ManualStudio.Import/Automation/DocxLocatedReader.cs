using System.Security.Cryptography;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Vml;
using DocumentFormat.OpenXml.Wordprocessing;

namespace ManualStudio.Import.Automation;

/// <summary>
/// Reads a .docx as a flat list of blocks while keeping zero-based body/paragraph/table/row/cell locators.
/// Merged cells are expanded by grid span but their text is never duplicated; vMerge continuations are blank.
/// Pictures inside table cells keep a cell-level locator instead of being dropped, and <c>StructureComplete</c> is only
/// true when nothing (text boxes, footnotes, endnotes, unreadable pictures) was left out of the evidence.
/// The reader never follows external relationships, macros or OLE payloads.
/// </summary>
public static class DocxLocatedReader
{
    public const string ParserVersion = "docx-located-v1";
    private const string MainPartUri = "/word/document.xml";

    public static LocatedDocument Read(string path)
    {
        var warnings = new List<string>();
        var blocks = new List<LocatedBlock>();
        var images = new List<LocatedImage>();
        using var document = WordprocessingDocument.Open(path, false);
        var main = document.MainDocumentPart ?? throw new InvalidDataException("DOCX 缺少主文档部件。");

        if (main.VbaProjectPart is not null)
            throw new InvalidDataException("来源包含 VBA 宏工程，按数据安全策略拒绝解析。");
        foreach (var _ in main.GetPartsOfType<EmbeddedObjectPart>())
            warnings.Add("文档包含 OLE 嵌入对象；未执行、未解析其内容。");
        foreach (var _ in main.GetPartsOfType<EmbeddedPackagePart>())
            warnings.Add("文档包含嵌入包；未执行、未解析其内容。");
        foreach (var relationship in main.ExternalRelationships)
            warnings.Add($"文档含外部关系 {relationship.Id}（{relationship.RelationshipType}），未访问。");
        foreach (var relationship in main.HyperlinkRelationships)
            warnings.Add($"文档含外部超链接 {relationship.Id}，未访问。");

        var body = main.Document?.Body;
        if (body is null)
            return new LocatedDocument([], [], ["DOCX 没有正文。且无法继续解析。"], false, ParserVersion);

        var bodyIndex = 0;
        var paragraphIndex = 0;
        var tableIndex = 0;
        var imageOrdinal = 0;
        var unreadable = 0;
        var unresolvedParts = 0;
        foreach (var _ in main.GetPartsOfType<EmbeddedObjectPart>()) unresolvedParts++;
        foreach (var _ in main.GetPartsOfType<EmbeddedPackagePart>()) unresolvedParts++;

        foreach (var element in body.ChildElements)
        {
            switch (element)
            {
                case Paragraph paragraph:
                {
                    var text = paragraph.InnerText.Trim();
                    var style = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
                    var heading = HeadingLevel(paragraph, style);
                    if (text.Length > 0)
                    {
                        blocks.Add(new LocatedBlock(blocks.Count,
                            heading is not null ? LocatedBlockKind.GroupHeading : LocatedBlockKind.Paragraph,
                            text,
                            new LocatedLocator(MainPartUri, bodyIndex, ParagraphIndex: paragraphIndex, RawTextHash: Hash(text)),
                            StyleName: style, HeadingLevel: heading));
                    }

                    foreach (var blip in paragraph.Descendants<DocumentFormat.OpenXml.Drawing.Blip>())
                    {
                        var embed = blip.Embed?.Value;
                        if (embed is null) continue;
                        var occurrence = ReadImage(main, embed, bodyIndex, paragraphIndex, imageOrdinal++, warnings);
                        if (occurrence is null) { unreadable++; continue; }
                        images.Add(occurrence);
                        blocks.Add(new LocatedBlock(blocks.Count, LocatedBlockKind.ImageAnchor, "",
                            occurrence.Locator, StyleName: style));
                    }
                    foreach (var vml in paragraph.Descendants<ImageData>())
                    {
                        var embed = vml.RelationshipId?.Value;
                        if (embed is null) continue;
                        var occurrence = ReadImage(main, embed, bodyIndex, paragraphIndex, imageOrdinal++, warnings);
                        if (occurrence is null) { unreadable++; continue; }
                        images.Add(occurrence);
                        blocks.Add(new LocatedBlock(blocks.Count, LocatedBlockKind.ImageAnchor, "",
                            occurrence.Locator, StyleName: style));
                    }
                    paragraphIndex++;
                    bodyIndex++;
                    break;
                }
                case Table table:
                {
                    var located = ReadTable(table, main, blocks.Count, bodyIndex, tableIndex, ref imageOrdinal,
                        warnings, out var cellImages, out var unreadableCells);
                    unreadable += unreadableCells;
                    blocks.Add(located);
                    foreach (var image in cellImages)
                    {
                        images.Add(image);
                        blocks.Add(new LocatedBlock(blocks.Count, LocatedBlockKind.ImageAnchor, "", image.Locator));
                    }
                    tableIndex++;
                    bodyIndex++;
                    break;
                }
                case SectionProperties:
                    break;
                default:
                    bodyIndex++;
                    break;
            }
        }

        // Text boxes, footnotes and endnotes are deliberately not flattened into body text; report instead of losing silently.
        var hasTextboxes = body.Descendants<TextBoxContent>().Any();
        if (hasTextboxes)
            warnings.Add("文档包含文本框；本轮只记录正文与表格，文本框内容未并入证据。");
        var hasFootnotes = main.FootnotesPart is not null;
        if (hasFootnotes)
            warnings.Add("文档含脚注；脚注未并入正文证据。");
        var hasEndnotes = main.EndnotesPart is not null;
        if (hasEndnotes)
            warnings.Add("文档含尾注；尾注未并入正文证据。");

        // OLE objects and embedded packages are deliberately not parsed, so the document is not fully covered even though
        // their existence is only a warning.
        var structureComplete = !hasTextboxes && !hasFootnotes && !hasEndnotes && unreadable == 0 && unresolvedParts == 0;
        return new LocatedDocument(blocks, images, warnings, structureComplete, ParserVersion);
    }

    private static LocatedBlock ReadTable(Table table, MainDocumentPart main, int blockIndex, int bodyIndex, int tableIndex,
        ref int imageOrdinal, List<string> warnings, out List<LocatedImage> cellImages, out int unreadableCells)
    {
        cellImages = [];
        unreadableCells = 0;
        var header = new List<string>();
        var rows = new List<IReadOnlyList<string>>();
        var cellLocators = new List<LocatedLocator>();
        var rowIndex = 0;
        foreach (var row in table.Elements<TableRow>())
        {
            var cells = new List<string>();
            var cellIndex = 0;
            foreach (var cell in row.Elements<TableCell>())
            {
                var props = cell.GetFirstChild<TableCellProperties>();
                var span = Math.Max(1, props?.GridSpan?.Val?.Value ?? 1);
                var merge = props?.VerticalMerge;
                var isContinuation = merge is not null
                    && (merge.Val is null || merge.Val.Value == MergedCellValues.Continue);
                var text = isContinuation ? "" : string.Join("\n", cell.Descendants<Paragraph>().Select(p => p.InnerText.Trim()).Where(t => t.Length > 0));
                if (cell.GetFirstChild<Table>() is not null)
                    warnings.Add($"表格 {tableIndex} 第 {rowIndex + 1} 行第 {cellIndex + 1} 列含嵌套表格；嵌套内容已作为单元格文字保留。");
                // Pictures inside a cell are content too: keep them with a cell-level locator instead of dropping them.
                foreach (var blip in cell.Descendants<DocumentFormat.OpenXml.Drawing.Blip>())
                {
                    var embed = blip.Embed?.Value;
                    if (embed is null) continue;
                    var occurrence = ReadImage(ReadMainPart(cell), embed, bodyIndex, null, imageOrdinal++,
                        warnings, tableIndex, rowIndex, cellIndex);
                    if (occurrence is null) { unreadableCells++; continue; }
                    cellImages.Add(occurrence);
                }
                foreach (var vml in cell.Descendants<ImageData>())
                {
                    var embed = vml.RelationshipId?.Value;
                    if (embed is null) continue;
                    var occurrence = ReadImage(ReadMainPart(cell), embed, bodyIndex, null, imageOrdinal++,
                        warnings, tableIndex, rowIndex, cellIndex);
                    if (occurrence is null) { unreadableCells++; continue; }
                    cellImages.Add(occurrence);
                }
                cells.Add(text);
                cellLocators.Add(new LocatedLocator(MainPartUri, bodyIndex,
                    TableIndex: tableIndex, RowIndex: rowIndex, CellIndex: cellIndex, RawTextHash: Hash(text)));
                for (var extra = 1; extra < span; extra++) cells.Add("");
                cellIndex += span;
            }
            if (rowIndex == 0) header.AddRange(cells);
            else rows.Add(cells);
            rowIndex++;
        }

        var textForIndex = string.Join("\n", header.Concat(rows.Select(r => string.Join(" | ", r))));
        return new LocatedBlock(blockIndex, LocatedBlockKind.Table, textForIndex,
            new LocatedLocator(MainPartUri, bodyIndex, TableIndex: tableIndex, RawTextHash: Hash(textForIndex)),
            TableHeader: header, TableRows: rows, CellLocators: cellLocators);
    }

    /// <summary>The cell only needs its owning part to resolve relationship ids; the caller always runs inside one document.</summary>
    private static MainDocumentPart ReadMainPart(OpenXmlElement element) =>
        element.Ancestors<Document>().FirstOrDefault()?.MainDocumentPart
        ?? throw new InvalidDataException("单元格图片缺少所属文档部件。");

    private static LocatedImage? ReadImage(MainDocumentPart main, string relationshipId, int bodyIndex, int? paragraphIndex,
        int ordinal, List<string> warnings, int? tableIndex = null, int? rowIndex = null, int? cellIndex = null)
    {
        try
        {
            if (main.GetPartById(relationshipId) is not ImagePart imagePart)
                return null;
            using var stream = imagePart.GetStream();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            var bytes = memory.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var partUri = imagePart.Uri.ToString();
            return new LocatedImage(relationshipId, partUri, hash, ordinal, imagePart.ContentType, bytes.LongLength,
                new LocatedLocator(MainPartUri, bodyIndex, ParagraphIndex: paragraphIndex,
                    TableIndex: tableIndex, RowIndex: rowIndex, CellIndex: cellIndex,
                    RelationshipId: relationshipId, ImagePartUri: partUri, ImageHash: hash,
                    ImageOccurrenceOrdinal: ordinal));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OpenXmlPackageException)
        {
            warnings.Add($"图片关系 {relationshipId} 无法读取：{ex.Message}");
            return null;
        }
    }

    private static int? HeadingLevel(Paragraph paragraph, string? style)
    {
        var outline = paragraph.ParagraphProperties?.OutlineLevel?.Val?.Value;
        if (outline is not null) return outline.Value + 1;
        if (style is null) return null;
        if (style.StartsWith("Heading", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(style.AsSpan(7), out var number))
            return number;
        if (style.Contains("標題", StringComparison.Ordinal) || style.Contains("标题", StringComparison.Ordinal))
            return 1;
        return null;
    }

    public static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
