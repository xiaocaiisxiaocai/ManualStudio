using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using A = DocumentFormat.OpenXml.Drawing;
using V = DocumentFormat.OpenXml.Vml;

namespace ManualStudio.Import.Word;

/// <summary>Reads a .docx body into <see cref="DocElement"/>s: headings from styles/outline levels, tables, inline pictures.</summary>
public static partial class DocxReader
{
    [GeneratedRegex(@"^(heading|標題|标题)\s*(\d)$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingName();

    private sealed record StyleInfo(int? Level, bool IsToc, bool IsList);

    public static IReadOnlyList<DocElement> Read(string path)
    {
        using var document = WordprocessingDocument.Open(path, false);
        var main = document.MainDocumentPart ?? throw new InvalidDataException("文件中沒有正文。");
        var styles = ReadStyles(main);
        var elements = new List<DocElement>();
        if (main.Document?.Body is { } body)
            ReadContainer(body, main, styles, elements);
        return elements;
    }

    private static Dictionary<string, StyleInfo> ReadStyles(MainDocumentPart main)
    {
        var result = new Dictionary<string, StyleInfo>(StringComparer.OrdinalIgnoreCase);
        var styles = main.StyleDefinitionsPart?.Styles?.Elements<Style>().ToList() ?? [];
        var byId = new Dictionary<string, Style>(StringComparer.OrdinalIgnoreCase);
        foreach (var style in styles)
            if (style.StyleId?.Value is { Length: > 0 } styleId)
                byId.TryAdd(styleId, style);

        StyleInfo Resolve(Style style, int depth)
        {
            var name = style.StyleName?.Val?.Value ?? "";
            int? level = style.StyleParagraphProperties?.OutlineLevel?.Val?.Value is int outline && outline < 9 ? outline + 1 : null;
            if (HeadingName().Match(name.Trim()) is { Success: true } match)
                level ??= int.Parse(match.Groups[2].Value);
            var isToc = name.StartsWith("toc", StringComparison.OrdinalIgnoreCase) || name.StartsWith("目錄") || name.StartsWith("目录");
            var isList = style.StyleParagraphProperties?.NumberingProperties is not null;
            if (depth < 8 && style.BasedOn?.Val?.Value is { } parentId && byId.TryGetValue(parentId, out var parent))
            {
                var inherited = Resolve(parent, depth + 1);
                level ??= inherited.Level;
                isList |= inherited.IsList;
            }
            return new StyleInfo(level, isToc, isList);
        }

        foreach (var (id, style) in byId)
            result[id] = Resolve(style, 0);
        return result;
    }

    private static void ReadContainer(OpenXmlElement container, MainDocumentPart main, Dictionary<string, StyleInfo> styles, List<DocElement> elements)
    {
        foreach (var child in container.ChildElements)
        {
            switch (child)
            {
                case Paragraph paragraph:
                    ReadParagraph(paragraph, main, styles, elements);
                    break;
                case Table table:
                    elements.Add(ReadTable(table));
                    // The flat import model cannot keep a picture inside a table cell, but it must not lose the picture.
                    // Preserve each placement immediately after the table so StructureBuilder can create image blocks.
                    foreach (var paragraph in table.Descendants<Paragraph>())
                        foreach (var image in Images(paragraph, main))
                            elements.Add(image);
                    break;
                case SdtBlock sdt:
                    var gallery = sdt.SdtProperties?.GetFirstChild<SdtContentDocPartObject>()?.GetFirstChild<DocPartGallery>()?.Val?.Value;
                    if (gallery?.Contains("Contents", StringComparison.OrdinalIgnoreCase) != true && sdt.SdtContentBlock is { } content)
                        ReadContainer(content, main, styles, elements);
                    break;
            }
        }
    }

    private static void ReadParagraph(Paragraph paragraph, MainDocumentPart main, Dictionary<string, StyleInfo> styles, List<DocElement> elements)
    {
        foreach (var image in Images(paragraph, main))
            elements.Add(image);

        var text = ParagraphText(paragraph).Trim();
        if (text.Length == 0)
            return;
        var properties = paragraph.ParagraphProperties;
        var style = properties?.ParagraphStyleId?.Val?.Value is { } id ? styles.GetValueOrDefault(id) : null;
        int? level = properties?.OutlineLevel?.Val?.Value is int outline && outline < 9 ? outline + 1 : style?.Level;
        var isList = properties?.NumberingProperties is not null || style?.IsList == true;
        elements.Add(new DocParagraph(text, level, isList, style?.IsToc == true));
    }

    /// <summary>Visible text: runs, tabs and breaks; field instructions are skipped (they live in FieldCode elements).</summary>
    private static string ParagraphText(OpenXmlElement element)
    {
        var builder = new StringBuilder();
        foreach (var node in element.Descendants())
        {
            switch (node)
            {
                case Text text:
                    builder.Append(text.Text);
                    break;
                case TabChar:
                    builder.Append('\t');
                    break;
                case Break:
                case CarriageReturn:
                    builder.Append('\n');
                    break;
                case NoBreakHyphen:
                    builder.Append('-');
                    break;
            }
        }
        return builder.ToString();
    }

    private static DocTable ReadTable(Table table)
    {
        var rows = new List<IReadOnlyList<string>>();
        foreach (var row in table.Elements<TableRow>())
        {
            // Descendants, not Elements: a nested table inside a cell is otherwise neither read as a table nor as body
            // text, so its content would disappear from the imported manual without any warning.
            var cells = row.Elements<TableCell>()
                .Select(cell => string.Join("\n", cell.Descendants<Paragraph>().Select(p => ParagraphText(p).Trim()).Where(t => t.Length > 0)))
                .ToList();
            rows.Add(cells);
        }
        return new DocTable(rows);
    }

    private static IEnumerable<DocImage> Images(Paragraph paragraph, MainDocumentPart main)
    {
        var ids = paragraph.Descendants<A.Blip>().Select(b => b.Embed?.Value)
            .Concat(paragraph.Descendants<V.ImageData>().Select(i => i.RelationshipId?.Value))
            .Where(id => id is not null);
        foreach (var id in ids)
        {
            if (!main.TryGetPartById(id!, out var openXmlPart) || openXmlPart is not ImagePart part)
                continue;
            var extension = part.ContentType switch
            {
                "image/jpeg" or "image/pjpeg" => ".jpg",
                "image/png" => ".png",
                "image/gif" => ".gif",
                "image/bmp" or "image/x-ms-bmp" => ".bmp",
                _ => null,
            };
            if (extension is null)
                continue;
            using var stream = part.GetStream();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            yield return new DocImage(copy.ToArray(), extension);
        }
    }
}
