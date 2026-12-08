using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using Microsoft.Extensions.Logging;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;

namespace ManualStudio.Export;

public sealed class ExportOptions
{
    /// <summary>Optional company .docx whose styles replace the built-in ones.</summary>
    public string? TemplatePath { get; init; }

    public string? CoverLogoPath { get; init; }

    /// <summary>Maps an asset name to a file path.</summary>
    public Func<string, string?> ResolveAsset { get; init; } = _ => null;

    /// <summary>Marks the document as a draft on the cover and in the page header of every page.</summary>
    public bool Draft { get; init; }
}

/// <summary>
/// Writes a rendered manual as .docx. All look-and-feel comes from paragraph styles, so a company template
/// can restyle the output without code changes; content order and numbering come from the renderer.
/// </summary>
public static class DocxExporter
{
    private static readonly ILogger Log = AppLog.For("Export");

    public static void Export(RenderedManual manual, string outputPath, ExportOptions options)
    {
        var started = Stopwatch.GetTimestamp();
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var document = WordprocessingDocument.Create(temporary, WordprocessingDocumentType.Document))
                new DocxWriter(document, manual, options).Write();
            if (File.Exists(fullPath))
                File.Replace(temporary, fullPath, null);
            else
                File.Move(temporary, fullPath);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.LogWarning(ex, "清理 Word 导出临时文件失败：{File}", temporary);
                }
            }
        }
        Log.LogInformation("导出 Word：{File}，语言 {Language}，{Sections} 节，{Size:N0} 字节，{Ms} ms", Path.GetFileName(outputPath),
            manual.Language, manual.AllSections().Count(), new FileInfo(fullPath).Length, AppLog.Since(started));
    }
}

internal sealed partial class DocxWriter(WordprocessingDocument document, RenderedManual manual, ExportOptions options)
{
    // A4 portrait, 2 cm margins.
    private const int PageWidth = 11906;
    private const int PageHeight = 16838;
    private const int Margin = 1134;
    private const int TextWidth = PageWidth - 2 * Margin;
    private const long EmuPerTwip = 635;
    private const long EmuPerPixel = 9525;
    private const long MaxImageHeight = 914400L * 8;
    private const int BulletAbstractId = 1;
    private const int DecimalAbstractId = 2;

    private readonly LanguageProfile _lang = LanguageProfile.TraditionalChinese;
    private readonly Dictionary<string, string> _imageIds = new(StringComparer.OrdinalIgnoreCase);
    private MainDocumentPart _main = null!;
    private Body _body = null!;
    private Numbering _numbering = null!;
    private int _nextNumId = 1;
    private int _bulletNumId;
    private uint _drawingId;

    [GeneratedRegex("(【待(?:填：[^】]*|確認[^】]*)】)")]
    private static partial Regex MarkerRegex();

    public void Write()
    {
        _main = document.AddMainDocumentPart();
        _body = new Body();
        _main.Document = new Document(_body);

        AddStyles();
        AddNumbering();
        _main.AddNewPart<DocumentSettingsPart>().Settings = new Settings(new UpdateFieldsOnOpen { Val = true });

        WriteCover();
        WriteContents();
        foreach (var section in manual.Sections)
            WriteSection(section);

        _body.Append(SectionProperties());
        _main.Document.Save();
    }

    // ---------- document parts ----------

    private void WriteCover()
    {
        if (options.CoverLogoPath is { } logo && File.Exists(logo) && Image(logo, 35) is { } logoParagraph)
            _body.Append(logoParagraph);

        _body.Append(Paragraph("", "Normal", spacingBefore: 2400));
        _body.Append(Paragraph(manual.Title, "Title"));
        _body.Append(Paragraph(manual.MachineName, "Subtitle"));
        if (options.Draft)
            _body.Append(new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Subtitle" }), DraftRun(32)));
        _body.Append(Paragraph("", "Normal", spacingBefore: 1800));

        const string separator = "：";
        var text = _lang.Text;
        foreach (var (label, value) in new[]
        {
            (text.Model, manual.MachineCode),
            (text.ManualNo, manual.ManualNo),
            (text.Version, manual.Version),
            (text.Date, manual.Date.ToString("yyyy-MM-dd")),
        })
        {
            if (!string.IsNullOrWhiteSpace(value))
                _body.Append(Paragraph(label + separator + value, "CoverInfo"));
        }
        _body.Append(new Paragraph(new Run(new Break { Type = BreakValues.Page })));
    }

    private void WriteContents()
    {
        _body.Append(Paragraph(_lang.Text.Contents, "TOCHeading"));
        _body.Append(new Paragraph(
            new Run(new FieldChar { FieldCharType = FieldCharValues.Begin, Dirty = true }),
            new Run(new FieldCode(" TOC \\o \"1-3\" \\h \\z \\u ") { Space = SpaceProcessingModeValues.Preserve }),
            new Run(new FieldChar { FieldCharType = FieldCharValues.Separate }),
            new Run(new Text(_lang.Text.TocHint)),
            new Run(new FieldChar { FieldCharType = FieldCharValues.End })));
    }

    private void WriteSection(RenderedSection section)
    {
        // A chapter's own text follows the chapter heading directly.
        if (!section.IsLead)
            _body.Append(Paragraph(section.Heading, $"Heading{Math.Min(section.Level, 4)}"));
        var isBom = section.ModuleType == ModuleType.Bom;
        foreach (var block in section.Blocks)
            WriteBlock(block, isBom);
        foreach (var child in section.Children)
            WriteSection(child);
    }

    private void WriteBlock(Block block, bool isBom = false)
    {
        switch (block)
        {
            case ParagraphBlock p:
                foreach (var line in Lines(p.Text))
                    _body.Append(Paragraph(line, "Normal"));
                break;
            case SubheadingBlock s:
                _body.Append(Paragraph(s.Text, "Subheading"));
                break;
            case ListBlock list:
                var numId = list.Ordered ? NewNumbering(DecimalAbstractId) : _bulletNumId;
                foreach (var item in list.Items.Where(i => !string.IsNullOrWhiteSpace(i)))
                    _body.Append(ListItem(item, numId));
                break;
            case TableBlock table:
                if (table.Header.Count > 0 || table.Rows.Count > 0)
                {
                    _body.Append(Table(table.Header, table.Rows, table.ColumnWeights, literalCells: isBom));
                    _body.Append(Spacer());
                }
                break;
            case ImageBlock image:
                AppendImage(image.Asset, image.WidthPercent, image.Caption);
                break;
            case NoticeBlock notice:
                _body.Append(Notice(notice));
                _body.Append(Spacer());
                break;
            case ScreenBlock screen:
                if (!string.IsNullOrWhiteSpace(screen.Asset))
                    AppendScreenImage(screen);
                if (screen.Elements.Count > 0)
                {
                    _body.Append(ScreenTable(screen.Elements));
                    _body.Append(Spacer());
                }
                break;
        }
    }

    /// <summary>Screenshots whose elements have positions get numbered callouts matching the element table.</summary>
    private void AppendScreenImage(ScreenBlock screen)
    {
        var callouts = screen.Elements
            .Select((element, index) => (Number: index + 1, element.Box))
            .Where(c => c.Box is not null)
            .Select(c => (c.Number, c.Box!.Value))
            .ToList();
        if (callouts.Count == 0 || options.ResolveAsset(screen.Asset!) is not { } source)
        {
            AppendImage(screen.Asset!, 100, screen.Caption);
            return;
        }

        var key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(
            "v2|" + source + "|" + File.GetLastWriteTimeUtc(source).Ticks + "|" + string.Join(";", callouts))));
        var annotated = Path.Combine(Path.GetTempPath(), "ManualStudio", "callouts", key + ".png");
        if (!File.Exists(annotated))
        {
            try
            {
                CalloutRenderer.Render(source, callouts, annotated);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // A failed annotation must not abort the export; the plain screenshot is still usable.
                _body.Append(Paragraph($"【標註圖產生失敗，已改用原圖：{ex.Message}】", "Normal"));
                AppendImage(screen.Asset!, 100, screen.Caption);
                return;
            }
        }
        if (Image(annotated, 100) is { } paragraph)
        {
            _body.Append(paragraph);
            if (!string.IsNullOrWhiteSpace(screen.Caption))
                _body.Append(Paragraph(screen.Caption, "Caption"));
            return;
        }
        // Cached annotated image may be unreadable or evicted concurrently: fall back to the original screenshot.
        AppendImage(screen.Asset!, 100, screen.Caption);
    }

    private void AppendImage(string asset, int widthPercent, string? caption)
    {
        var path = options.ResolveAsset(asset);
        if (path is not null && Image(path, widthPercent) is { } paragraph)
            _body.Append(paragraph);
        else
            _body.Append(Paragraph($"【圖片遺失：{asset}】", "Normal"));
        if (!string.IsNullOrWhiteSpace(caption))
            _body.Append(Paragraph(caption, "Caption"));
    }

    // ---------- paragraphs and runs ----------

    private static IEnumerable<string> Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n');

    private Paragraph Paragraph(string text, string style, int? spacingBefore = null, bool forceBold = false, bool literal = false)
    {
        var properties = new ParagraphProperties(new ParagraphStyleId { Val = style });
        if (spacingBefore is int before)
            properties.Append(new SpacingBetweenLines { Before = before.ToString() });
        var paragraph = new Paragraph(properties);
        paragraph.Append(Runs(text, forceBold, literal));
        return paragraph;
    }

    private Paragraph ListItem(string text, int numId)
    {
        var paragraph = new Paragraph(new ParagraphProperties(
            new ParagraphStyleId { Val = "ListParagraph" },
            new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = numId })));
        paragraph.Append(Runs(text));
        return paragraph;
    }

    private static Paragraph Spacer() =>
        new(new ParagraphProperties(new ParagraphStyleId { Val = "Spacer" }));

    /// <summary>
    /// XML 1.0 forbids most control characters and unpaired surrogates, while allowing valid supplementary Unicode
    /// scalar values (U+10000..U+10FFFF, e.g. CJK Extension B–I characters). Filtering by Rune keeps rare Traditional
    /// Chinese characters intact while stripping illegal control codes.
    /// </summary>
    private static string XmlSafe(string text)
    {
        var clean = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    i++;
                    continue;
                }
                clean = false;
                break;
            }
            if (!XmlConvert.IsXmlChar(c))
            {
                clean = false;
                break;
            }
        }
        if (clean)
            return text;

        var builder = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                builder.Append(c);
                builder.Append(text[++i]);
            }
            else if (XmlConvert.IsXmlChar(c))
            {
                builder.Append(c);
            }
        }
        return builder.ToString();
    }

    /// <summary>Bold spans become bold runs; 【待填】/【待確認】 markers are highlighted so reviewers cannot miss them.</summary>
    private static IEnumerable<Run> Runs(string text, bool forceBold = false, bool literal = false)
    {
        IEnumerable<InlineRun> spans = literal ? [new InlineRun(text, false)] : InlineText.Parse(text);
        foreach (var inline in spans)
        {
            foreach (var part in MarkerRegex().Split(inline.Text))
            {
                if (part.Length == 0)
                    continue;
                var marker = MarkerRegex().IsMatch(part);
                var properties = new RunProperties();
                if (forceBold || inline.Bold)
                {
                    properties.Append(new Bold());
                    properties.Append(new BoldComplexScript());
                }
                if (marker)
                    properties.Append(new Highlight { Val = HighlightColorValues.Yellow });
                var run = new Run();
                if (properties.HasChildren)
                    run.Append(properties);
                run.Append(new Text(XmlSafe(part)) { Space = SpaceProcessingModeValues.Preserve });
                yield return run;
            }
        }
    }

    // ---------- tables ----------

    private Table Table(IReadOnlyList<string> header, IReadOnlyList<IReadOnlyList<string>> rows, IReadOnlyList<int>? weights, bool literalCells = false)
    {
        var columns = Math.Max(header.Count, rows.Count == 0 ? 0 : rows.Max(r => r.Count));
        columns = Math.Max(columns, 1);
        var widths = ColumnWidths(columns, weights);
        var table = new Table(
            new TableProperties(
                new TableWidth { Width = TextWidth.ToString(), Type = TableWidthUnitValues.Dxa },
                new TableBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 4, Color = "8EAADB" },
                    new LeftBorder { Val = BorderValues.Single, Size = 4, Color = "8EAADB" },
                    new BottomBorder { Val = BorderValues.Single, Size = 4, Color = "8EAADB" },
                    new RightBorder { Val = BorderValues.Single, Size = 4, Color = "8EAADB" },
                    new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "8EAADB" },
                    new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "8EAADB" }),
                new TableLayout { Type = TableLayoutValues.Fixed },
                new TableCellMarginDefault(
                    new TopMargin { Width = "40", Type = TableWidthUnitValues.Dxa },
                    new TableCellLeftMargin { Width = 85, Type = TableWidthValues.Dxa },
                    new BottomMargin { Width = "40", Type = TableWidthUnitValues.Dxa },
                    new TableCellRightMargin { Width = 85, Type = TableWidthValues.Dxa })),
            new TableGrid(widths.Select(w => new GridColumn { Width = w.ToString() })));

        if (header.Count > 0)
            table.Append(Row(header, widths, isHeader: true, literalCells: false));
        foreach (var row in rows)
            table.Append(Row(row, widths, isHeader: false, literalCells: literalCells));
        return table;
    }

    private TableRow Row(IReadOnlyList<string> cells, int[] widths, bool isHeader, bool literalCells = false)
    {
        var row = new TableRow();
        if (isHeader)
            row.Append(new TableRowProperties(new TableHeader(), new CantSplit()));
        for (var i = 0; i < widths.Length; i++)
            row.Append(Cell(i < cells.Count ? cells[i] : "", widths[i], isHeader ? "D9E2F3" : null, bold: isHeader, literal: !isHeader && literalCells));
        return row;
    }

    private TableCell Cell(string text, int width, string? fill, bool bold = false, int span = 1, bool literal = false)
    {
        var properties = new TableCellProperties(new TableCellWidth { Width = width.ToString(), Type = TableWidthUnitValues.Dxa });
        if (span > 1)
            properties.Append(new GridSpan { Val = span });
        if (fill is not null)
            properties.Append(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = fill });
        var cell = new TableCell(properties);
        foreach (var line in Lines(text))
            cell.Append(Paragraph(line, "TableText", forceBold: bold && line.Length > 0, literal: literal));
        return cell;
    }

    private static int[] ColumnWidths(int columns, IReadOnlyList<int>? weights)
    {
        var w = Enumerable.Range(0, columns)
            .Select(i => weights is not null && i < weights.Count && weights[i] > 0 ? weights[i] : 0)
            .ToArray();
        var assigned = w.Sum();
        var unassigned = w.Count(x => x == 0);
        var fallback = unassigned == 0 ? 0 : Math.Max(1, assigned == 0 ? 1 : assigned / Math.Max(1, columns - unassigned));
        for (var i = 0; i < w.Length; i++)
            if (w[i] == 0)
                w[i] = fallback;
        var total = w.Sum();
        var widths = w.Select(x => TextWidth * x / total).ToArray();
        widths[^1] += TextWidth - widths.Sum();
        return widths;
    }

    /// <summary>Thumbnail column max width/height: ≈1.9 cm × 2.5 cm so narrow vertical crops never blow up a table row.</summary>
    private const long ThumbnailWidthEmu = 685800;
    private const long ThumbnailMaxHeightEmu = 914400;

    /// <summary>
    /// Element table matching the numbered callouts. The screen text always stays as printed on the HMI so readers can find
    /// it.
    /// </summary>
    private Table ScreenTable(IReadOnlyList<ScreenElement> elements)
    {
        var text = _lang.Text;
        (string Header, int Weight, Func<ScreenElement, string> Value, bool Bold, bool Literal)[] columns =
            [(text.ElementLabel, 28, e => e.Label, true, true), (text.ElementDescription, 64, e => e.Description, false, false)];

        // The thumbnail column appears only when illustrations exist, so manuals without crops keep the exact table
        // structure (and tests) they always had.
        var withArt = elements.Any(e => !string.IsNullOrWhiteSpace(e.ImageAsset));
        if (withArt)
        {
            var last = columns[^1];
            columns[^1] = (last.Header, Math.Max(26, last.Weight - 14), last.Value, last.Bold, last.Literal);
        }

        int[] weights = [8, ..(withArt ? new[] { 14 } : []), .. columns.Select(c => c.Weight)];
        var widths = ColumnWidths(weights.Length, weights);
        var table = Table([text.ElementNo, ..(withArt ? new[] { text.ElementImage } : []), .. columns.Select(c => c.Header)], [], weights);
        string? group = null;
        var number = 0;
        foreach (var element in elements)
        {
            if (!string.IsNullOrWhiteSpace(element.Group) && element.Group != group)
            {
                group = element.Group;
                table.Append(new TableRow(new TableRowProperties(new CantSplit()), Cell(group, TextWidth, "EDEDED", bold: true, span: weights.Length)));
            }
            number++;
            var row = new TableRow(new TableRowProperties(new CantSplit()));
            row.Append(Cell(number.ToString(), widths[0], null));
            if (withArt)
                row.Append(ThumbnailCell(element.ImageAsset, widths[1]));
            for (var i = 0; i < columns.Length; i++)
                row.Append(Cell(columns[i].Value(element), widths[i + 1 + (withArt ? 1 : 0)], null, bold: columns[i].Bold, literal: columns[i].Literal));
            table.Append(row);
        }
        return table;
    }

    private Table Notice(NoticeBlock notice)
    {
        var (border, fill) = notice.Level switch
        {
            NoticeLevel.Note => ("2F5597", "DEEAF6"),
            NoticeLevel.Caution => ("BF8F00", "FFF2CC"),
            NoticeLevel.Warning => ("C55A11", "FBE4D5"),
            _ => ("C00000", "F8CBAD"),
        };
        var label = _lang.Text.NoticeLabels[notice.Level];
        var symbol = notice.Level == NoticeLevel.Note ? "ⓘ" : "⚠";
        var lines = Lines(notice.Text).ToList();
        lines[0] = $"**{symbol} {label}** {lines[0]}";

        var cell = new TableCell(new TableCellProperties(
            new TableCellWidth { Width = TextWidth.ToString(), Type = TableWidthUnitValues.Dxa },
            new TableCellBorders(
                new TopBorder { Val = BorderValues.Nil },
                new LeftBorder { Val = BorderValues.Single, Size = 24, Color = border },
                new BottomBorder { Val = BorderValues.Nil },
                new RightBorder { Val = BorderValues.Nil }),
            new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = fill }));
        foreach (var line in lines)
            cell.Append(Paragraph(line, "NoticeText"));

        return new Table(
            new TableProperties(
                new TableWidth { Width = TextWidth.ToString(), Type = TableWidthUnitValues.Dxa },
                new TableLayout { Type = TableLayoutValues.Fixed }),
            new TableGrid(new GridColumn { Width = TextWidth.ToString() }),
            new TableRow(new TableRowProperties(new CantSplit()), cell));
    }

    // ---------- images ----------

    private Paragraph? Image(string path, int widthPercent)
    {
        // An unreadable/unsupported image (for example a legacy WebP) becomes the documented missing-image placeholder
        // instead of a Word part labelled PNG with non-PNG bytes, which Word cannot open.
        if (!File.Exists(path) || ImageInfo.TryRead(path) is not { } size)
            return null;
        var (pixelWidth, pixelHeight) = size;
        long cx = pixelWidth * EmuPerPixel;
        long cy = pixelHeight * EmuPerPixel;
        var maxWidth = TextWidth * EmuPerTwip * Math.Clamp(widthPercent, 1, 100) / 100;
        if (cx > maxWidth)
        {
            cy = cy * maxWidth / cx;
            cx = maxWidth;
        }
        if (cy > MaxImageHeight)
        {
            cx = cx * MaxImageHeight / cy;
            cy = MaxImageHeight;
        }
        cx = Math.Max(1, cx);
        cy = Math.Max(1, cy);

        return new Paragraph(
            new ParagraphProperties(new ParagraphStyleId { Val = "Figure" }),
            InlineImage(path, cx, cy));
    }

    private string EnsureImagePart(string path)
    {
        if (_imageIds.TryGetValue(path, out var relationshipId))
            return relationshipId;
        var part = _main.AddImagePart(ImagePartTypeFor(path));
        using (var stream = File.OpenRead(path))
            part.FeedData(stream);
        relationshipId = _main.GetIdOfPart(part);
        _imageIds[path] = relationshipId;
        return relationshipId;
    }

    private Run InlineImage(string path, long cx, long cy)
    {
        var relationshipId = EnsureImagePart(path);
        var id = ++_drawingId;
        var drawing = new Drawing(new DW.Inline(
            new DW.Extent { Cx = cx, Cy = cy },
            new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
            new DW.DocProperties { Id = id, Name = $"Picture {id}" },
            new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
            new A.Graphic(new A.GraphicData(
                new PIC.Picture(
                    new PIC.NonVisualPictureProperties(
                        new PIC.NonVisualDrawingProperties { Id = 0U, Name = Path.GetFileName(path) },
                        new PIC.NonVisualPictureDrawingProperties()),
                    new PIC.BlipFill(new A.Blip { Embed = relationshipId }, new A.Stretch(new A.FillRectangle())),
                    new PIC.ShapeProperties(
                        new A.Transform2D(new A.Offset { X = 0L, Y = 0L }, new A.Extents { Cx = cx, Cy = cy }),
                        new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
            { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
        {
            DistanceFromTop = 0U,
            DistanceFromBottom = 0U,
            DistanceFromLeft = 0U,
            DistanceFromRight = 0U,
        });
        return new Run(drawing);
    }

    /// <summary>
    /// Fixed-width thumbnail cell for element illustrations (aspect preserved, height bounded). A missing file yields an
    /// empty cell: the picture is supplementary, so it must never break the table or the export.
    /// </summary>
    private TableCell ThumbnailCell(string? asset, int columnWidth)
    {
        var properties = new TableCellProperties(
            new TableCellWidth { Width = columnWidth.ToString(), Type = TableWidthUnitValues.Dxa });
        var paragraph = new Paragraph(new ParagraphProperties(
            new ParagraphStyleId { Val = "Normal" },
            new SpacingBetweenLines { Before = "20", After = "20" }));
        if (!string.IsNullOrWhiteSpace(asset) && options.ResolveAsset(asset) is { } path && ImageInfo.TryRead(path) is { } size)
        {
            var (pixelWidth, pixelHeight) = size;
            long cx = ThumbnailWidthEmu;
            long cy = pixelWidth <= 0 ? ThumbnailWidthEmu : (long)(cx * (double)pixelHeight / pixelWidth);
            if (cy > ThumbnailMaxHeightEmu)
            {
                cx = (long)(cx * (double)ThumbnailMaxHeightEmu / cy);
                cy = ThumbnailMaxHeightEmu;
            }
            cx = Math.Max(1, cx);
            cy = Math.Max(1, cy);
            paragraph.Append(InlineImage(path, cx, cy));
        }
        return new TableCell(properties, paragraph);
    }

    /// <summary>Chooses the part type from the bytes; a mislabeled extension must not produce a Word part Word rejects.</summary>
    private static PartTypeInfo ImagePartTypeFor(string path)
    {
        Span<byte> header = stackalloc byte[8];
        var read = 0;
        try
        {
            using var stream = File.OpenRead(path);
            read = stream.Read(header);
        }
        catch (IOException)
        {
        }
        if (read >= 8 && header[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return ImagePartType.Png;
        if (read >= 3 && header[0] == 0xFF && header[1] == 0xD8)
            return ImagePartType.Jpeg;
        if (read >= 3 && header[0] == 'G' && header[1] == 'I' && header[2] == 'F')
            return ImagePartType.Gif;
        if (read >= 2 && header[0] == 'B' && header[1] == 'M')
            return ImagePartType.Bmp;
        return ImagePartType.Png;
    }

    // ---------- numbering ----------

    private void AddNumbering()
    {
        _numbering = new Numbering(AbstractList(BulletAbstractId, bullet: true), AbstractList(DecimalAbstractId, bullet: false));
        _main.AddNewPart<NumberingDefinitionsPart>().Numbering = _numbering;
        _bulletNumId = NewNumbering(BulletAbstractId);
    }

    private static AbstractNum AbstractList(int id, bool bullet) =>
        new(
            new MultiLevelType { Val = MultiLevelValues.SingleLevel },
            new Level(
                new StartNumberingValue { Val = 1 },
                new NumberingFormat { Val = bullet ? NumberFormatValues.Bullet : NumberFormatValues.Decimal },
                new LevelText { Val = bullet ? "•" : "%1." },
                new LevelJustification { Val = LevelJustificationValues.Left },
                new PreviousParagraphProperties(new Indentation { Left = "425", Hanging = "425" }))
            { LevelIndex = 0 })
        { AbstractNumberId = id };

    /// <summary>Each ordered list gets its own instance so numbering restarts at 1.</summary>
    private int NewNumbering(int abstractId)
    {
        var id = _nextNumId++;
        _numbering.Append(new NumberingInstance(
            new AbstractNumId { Val = abstractId },
            new LevelOverride(new StartOverrideNumberingValue { Val = 1 }) { LevelIndex = 0 })
        { NumberID = id });
        return id;
    }

    // ---------- section, header, footer ----------

    private SectionProperties SectionProperties()
    {
        var header = _main.AddNewPart<HeaderPart>();
        var headerParagraph = Paragraph(manual.Title, "Header");
        if (options.Draft)
        {
            headerParagraph.InsertAfter(new Run(new Text("　") { Space = SpaceProcessingModeValues.Preserve }), headerParagraph.ParagraphProperties);
            headerParagraph.InsertAfter(DraftRun(18), headerParagraph.ParagraphProperties);
        }
        header.Header = new Header(headerParagraph);
        var footer = _main.AddNewPart<FooterPart>();
        var pageFormat = _lang.Text.PageFormat.Split("{0}");
        var footerParagraph = new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = "Footer" }));
        footerParagraph.Append(new Run(new Text(pageFormat[0]) { Space = SpaceProcessingModeValues.Preserve }));
        footerParagraph.Append(new SimpleField(new Run(new Text("1"))) { Instruction = " PAGE " });
        if (pageFormat.Length > 1)
            footerParagraph.Append(new Run(new Text(pageFormat[1]) { Space = SpaceProcessingModeValues.Preserve }));
        footer.Footer = new Footer(footerParagraph);

        return new SectionProperties(
            new HeaderReference { Type = HeaderFooterValues.Default, Id = _main.GetIdOfPart(header) },
            new FooterReference { Type = HeaderFooterValues.Default, Id = _main.GetIdOfPart(footer) },
            new PageSize { Width = PageWidth, Height = PageHeight },
            new PageMargin { Top = Margin, Right = Margin, Bottom = Margin, Left = Margin, Header = 567, Footer = 567, Gutter = 0 },
            new TitlePage());
    }

    /// <summary>The red draft marking; <paramref name="halfPoints"/> is the font size in half-points.</summary>
    private Run DraftRun(int halfPoints) => new(
        new RunProperties(new Bold(), new Color { Val = "C00000" }, new FontSize { Val = halfPoints.ToString() }),
        new Text(_lang.Text.DraftMark));

    // ---------- styles ----------

    private void AddStyles()
    {
        var part = _main.AddNewPart<StyleDefinitionsPart>();
        Styles? styles = null;
        if (options.TemplatePath is { } templatePath && File.Exists(templatePath))
        {
            ValidateTemplatePackage(templatePath);
            using var template = WordprocessingDocument.Open(templatePath, false);
            if (template.MainDocumentPart?.StyleDefinitionsPart?.Styles is { } templateStyles)
                styles = (Styles)templateStyles.CloneNode(true);
        }
        styles ??= new Styles();

        styles.DocDefaults?.Remove();
        styles.InsertAt(DocDefaults(), 0);
        var existing = styles.Elements<Style>().Select(s => s.StyleId?.Value).ToHashSet();
        foreach (var style in DefaultStyles())
            if (!existing.Contains(style.StyleId?.Value))
                styles.Append(style);
        part.Styles = styles;
    }

    private static void ValidateTemplatePackage(string path)
    {
        const long maxExpandedBytes = 256L * 1024 * 1024;
        const int maxEntries = 20_000;
        var info = new FileInfo(path);
        if (info.Length > maxExpandedBytes)
            throw new InvalidDataException($"Word 模板文件过大（{info.Length / 1024 / 1024} MB），请使用正常的 .docx 模板。");
        using var zip = ZipFile.OpenRead(path);
        if (zip.Entries.Count > maxEntries)
            throw new InvalidDataException("Word 模板包含过多条目，已拒绝加载。");
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            total += entry.Length;
            if (total > maxExpandedBytes)
                throw new InvalidDataException("Word 模板解压后体积超过 256 MB 上限，已拒绝加载。");
        }
    }

    private DocDefaults DocDefaults() => new(
        new RunPropertiesDefault(new RunPropertiesBaseStyle(
            Fonts(),
            new FontSize { Val = "21" },
            new FontSizeComplexScript { Val = "21" },
            Languages())),
        new ParagraphPropertiesDefault(new ParagraphPropertiesBaseStyle(
            new SpacingBetweenLines { After = "80", Line = "300", LineRule = LineSpacingRuleValues.Auto })));

    private RunFonts Fonts() => new()
    {
        Ascii = _lang.LatinFont,
        HighAnsi = _lang.LatinFont,
        EastAsia = _lang.EastAsiaFont,
        ComplexScript = _lang.ComplexFont,
    };

    private Languages Languages()
    {
        var languages = new Languages { Val = _lang.LatinLang };
        if (_lang.EastAsiaLang is not null)
            languages.EastAsia = _lang.EastAsiaLang;
        if (_lang.ComplexLang is not null)
            languages.Bidi = _lang.ComplexLang;
        return languages;
    }

    private static IEnumerable<Style> DefaultStyles()
    {
        yield return ParagraphStyle("Normal", "Normal", null, default, default, isDefault: true);
        yield return ParagraphStyle("Title", "Title", "Normal",
            [new SpacingBetweenLines { After = "240" }, new Justification { Val = JustificationValues.Center }],
            [new Bold(), new BoldComplexScript(), new Color { Val = "1F3864" }, new FontSize { Val = "56" }, new FontSizeComplexScript { Val = "56" }]);
        yield return ParagraphStyle("Subtitle", "Subtitle", "Normal",
            [new Justification { Val = JustificationValues.Center }],
            [new Color { Val = "44546A" }, new FontSize { Val = "32" }, new FontSizeComplexScript { Val = "32" }]);
        yield return ParagraphStyle("CoverInfo", "Cover Info", "Normal",
            [new Justification { Val = JustificationValues.Center }],
            [new FontSize { Val = "24" }, new FontSizeComplexScript { Val = "24" }]);
        yield return ParagraphStyle("TOCHeading", "TOC Heading", "Normal",
            [new SpacingBetweenLines { After = "240" }],
            [new Bold(), new BoldComplexScript(), new Color { Val = "1F3864" }, new FontSize { Val = "32" }, new FontSizeComplexScript { Val = "32" }]);

        (int Size, string Before)[] headings = [(32, "0"), (26, "240"), (23, "200"), (21, "160")];
        for (var i = 0; i < headings.Length; i++)
        {
            var level = i + 1;
            List<OpenXmlElement> paragraph = [new KeepNext(), new KeepLines()];
            if (level == 1)
                paragraph.Add(new PageBreakBefore());
            paragraph.Add(new SpacingBetweenLines { Before = headings[i].Before, After = "160" });
            paragraph.Add(new OutlineLevel { Val = i });
            var size = headings[i].Size.ToString();
            yield return ParagraphStyle($"Heading{level}", $"heading {level}", "Normal", paragraph,
                [new Bold(), new BoldComplexScript(), new Color { Val = level == 1 ? "1F3864" : "2F5496" }, new FontSize { Val = size }, new FontSizeComplexScript { Val = size }],
                next: "Normal");
        }

        yield return ParagraphStyle("Subheading", "Subheading", "Normal",
            [new KeepNext(), new SpacingBetweenLines { Before = "160", After = "60" }],
            [new Bold(), new BoldComplexScript()], next: "Normal");
        yield return ParagraphStyle("ListParagraph", "List Paragraph", "Normal",
            [new SpacingBetweenLines { After = "40" }, new Indentation { Left = "425", Hanging = "425" }], default);
        yield return ParagraphStyle("TableText", "Table Text", "Normal",
            [new SpacingBetweenLines { After = "0", Line = "264", LineRule = LineSpacingRuleValues.Auto }],
            [new FontSize { Val = "19" }, new FontSizeComplexScript { Val = "19" }]);
        yield return ParagraphStyle("NoticeText", "Notice Text", "Normal",
            [new SpacingBetweenLines { Before = "40", After = "40" }], default);
        yield return ParagraphStyle("Figure", "Figure", "Normal",
            [new KeepNext(), new SpacingBetweenLines { Before = "120", After = "60" }, new Justification { Val = JustificationValues.Center }], default);
        yield return ParagraphStyle("Caption", "caption", "Normal",
            [new SpacingBetweenLines { After = "160" }, new Justification { Val = JustificationValues.Center }],
            [new Color { Val = "595959" }, new FontSize { Val = "18" }, new FontSizeComplexScript { Val = "18" }]);
        yield return ParagraphStyle("Spacer", "Spacer", "Normal",
            [new SpacingBetweenLines { After = "0", Line = "120", LineRule = LineSpacingRuleValues.Exact }], default);
        yield return ParagraphStyle("Header", "header", "Normal",
            [new Justification { Val = JustificationValues.Right }],
            [new Color { Val = "7F7F7F" }, new FontSize { Val = "18" }, new FontSizeComplexScript { Val = "18" }]);
        yield return ParagraphStyle("Footer", "footer", "Normal",
            [new Justification { Val = JustificationValues.Center }],
            [new Color { Val = "7F7F7F" }, new FontSize { Val = "18" }, new FontSizeComplexScript { Val = "18" }]);
        for (var level = 1; level <= 3; level++)
            yield return ParagraphStyle($"TOC{level}", $"toc {level}", "Normal",
                [new SpacingBetweenLines { After = "60" }, new Indentation { Left = ((level - 1) * 420).ToString() }], default);
    }

    /// <summary>Builds a paragraph style; child elements are given in schema order by the callers.</summary>
    private static Style ParagraphStyle(string id, string name, string? basedOn,
        IReadOnlyList<OpenXmlElement>? paragraph, IReadOnlyList<OpenXmlElement>? run, string? next = null, bool isDefault = false)
    {
        var style = new Style { Type = StyleValues.Paragraph, StyleId = id };
        if (isDefault)
            style.Default = true;
        style.Append(new StyleName { Val = name });
        if (basedOn is not null)
            style.Append(new BasedOn { Val = basedOn });
        if (next is not null)
            style.Append(new NextParagraphStyle { Val = next });
        style.Append(new PrimaryStyle());
        if (paragraph is { Count: > 0 })
            style.Append(new StyleParagraphProperties(paragraph));
        if (run is { Count: > 0 })
            style.Append(new StyleRunProperties(run));
        return style;
    }
}
