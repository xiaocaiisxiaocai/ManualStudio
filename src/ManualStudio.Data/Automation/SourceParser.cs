using System.Security.Cryptography;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Import;
using ManualStudio.Import.Automation;
using ManualStudio.Import.Word;
using Microsoft.EntityFrameworkCore;
using ParsedImage = ManualStudio.Automation.Contracts.Sources.ImageOccurrence;

namespace ManualStudio.Data.Automation;

/// <summary>
/// Parses a stored source revision into located blocks. DOCX keeps physical locators; legacy .doc reuses
/// the existing binary reader and reports that floating shapes/text boxes may not be locatable.
/// </summary>
public sealed class SourceParser(DataContextFactory factory, SourceStore sources) : ISourceParser
{
    private const string DocParserVersion = "doc-located-v1";
    private const string TextParserVersion = "text-located-v1";

    public bool CanParse(string mediaType, string fileName)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        return extension is ".docx" or ".doc" or ".txt" or ".csv" or ".tsv" or ".xlsx" or ".xlsm" or ".pdf"
            or ".png" or ".jpg" or ".jpeg" or ".bmp";
    }

    public async Task<CommandResult<ParsedArtifact>> ParseAsync(SourceRevisionSummary revision, ParserOptions options,
        CancellationToken ct = default)
    {
        try
        {
            var path = await ResolvePathAsync(revision.SourceRevisionId, ct);
            if (path is null)
                return CommandResult<ParsedArtifact>.Rejected(AutomationErrorCodes.EvidenceMissing, "来源 blob 文件缺失。");
            var extension = Path.GetExtension(revision.DisplayName).ToLowerInvariant();
            var artifact = extension switch
            {
                ".docx" or ".docm" => ParseDocx(revision, path, options),
                ".doc" => ParseDoc(revision, path),
                ".csv" or ".tsv" or ".xlsx" or ".xlsm" => ParseTable(revision, path),
                ".txt" => ParseText(revision, path),
                ".pdf" => ParsePdf(revision, path),
                ".png" or ".jpg" or ".jpeg" or ".bmp" => ParseImage(revision, path, extension),
                _ => throw new InvalidDataException($"不支持的文件类型：{extension}"),
            };
            return CommandResult<ParsedArtifact>.Ok(artifact);
        }
        catch (InvalidDataException ex)
        {
            return CommandResult<ParsedArtifact>.Rejected(AutomationErrorCodes.SourceParseFailed, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return CommandResult<ParsedArtifact>.Permanent(AutomationErrorCodes.SourceParseFailed, "读取来源失败：" + ex.Message);
        }
    }

    private async Task<string?> ResolvePathAsync(Guid revisionId, CancellationToken ct)
    {
        await using var db = factory.Create();
        var relative = await (from rev in db.SourceRevisions.AsNoTracking()
                              join blob in db.SourceBlobs.AsNoTracking() on rev.BlobHash equals blob.Hash
                              where rev.Id == revisionId
                              select blob.RelativePath).SingleOrDefaultAsync(ct);
        if (relative is null) return null;
        var full = sources.SafePath(relative);
        return File.Exists(full) ? full : null;
    }

    private static ParsedArtifact ParseDocx(SourceRevisionSummary revision, string path, ParserOptions options)
    {
        var located = DocxLocatedReader.Read(path);
        var blocks = located.Blocks.Select(b => new ParsedBlock(b.Index, Map(b.Kind), b.Text,
            new SourceLocator(revision.SourceRevisionId, b.Locator.PartUri, b.Locator.BodyBlockIndex,
                b.Locator.ParagraphIndex, b.Locator.TableIndex, b.Locator.RowIndex, b.Locator.CellIndex,
                b.Locator.RelationshipId, b.Locator.ImagePartUri, b.Locator.ImageHash,
                b.Locator.ImageOccurrenceOrdinal, b.Locator.RawTextHash),
            b.TableHeader, b.TableRows, b.StyleName, b.GroupHeading)).ToList();
        var images = located.Images.Select(i => new ParsedImage(i.RelationshipId, i.ImagePartUri, i.ImageHash,
            i.OccurrenceOrdinal, new SourceLocator(revision.SourceRevisionId, "/word/document.xml",
                i.Locator.BodyBlockIndex, i.Locator.ParagraphIndex, RelationshipId: i.RelationshipId,
                ImagePartUri: i.ImagePartUri, ImageHash: i.ImageHash, ImageOccurrenceOrdinal: i.OccurrenceOrdinal),
            i.MediaType, i.ByteLength)).ToList();
        return new ParsedArtifact(revision.SourceRevisionId, located.ParserVersion, blocks, images, located.Warnings,
            located.StructureComplete);
    }

    private static ParsedArtifact ParseDoc(SourceRevisionSummary revision, string path)
    {
        var elements = WordDocumentReader.Read(path);
        var blocks = new List<ParsedBlock>();
        var images = new List<ParsedImage>();
        var warnings = new List<string>
        {
            "旧版 .doc 使用当前二进制读取器；浮动图形、文本框和精确表格坐标可能无法定位。",
        };
        var bodyIndex = 0;
        var paragraphIndex = 0;
        var tableIndex = 0;
        var imageOrdinal = 0;
        foreach (var element in elements)
        {
            switch (element)
            {
                case DocParagraph paragraph when !string.IsNullOrWhiteSpace(paragraph.Text):
                    var text = paragraph.Text.Trim();
                    blocks.Add(new ParsedBlock(blocks.Count,
                        paragraph.HeadingLevel is not null ? ParsedBlockKind.GroupHeading : ParsedBlockKind.Paragraph,
                        text, new SourceLocator(revision.SourceRevisionId, "/word/document.xml", bodyIndex,
                            ParagraphIndex: paragraphIndex, RawTextHash: Hash(text))));
                    paragraphIndex++;
                    break;
                case DocParagraph:
                    paragraphIndex++;
                    break;
                case DocTable table:
                    var rows = table.Rows;
                    var header = rows.Count > 0 ? rows[0].ToList() : [];
                    var data = rows.Skip(1).Select(r => (IReadOnlyList<string>)r.ToList()).ToList();
                    var tableText = string.Join("\n", header.Concat(data.Select(r => string.Join(" | ", r))));
                    blocks.Add(new ParsedBlock(blocks.Count, ParsedBlockKind.Table, tableText,
                        new SourceLocator(revision.SourceRevisionId, "/word/document.xml", bodyIndex,
                            TableIndex: tableIndex, RawTextHash: Hash(tableText)),
                        header, data));
                    tableIndex++;
                    break;
                case DocImage image:
                    var hash = Hash(image.Data);
                    var partUri = $"/word/media/image{imageOrdinal + 1}{image.Extension}";
                    var locator = new SourceLocator(revision.SourceRevisionId, "/word/document.xml", bodyIndex,
                        ImagePartUri: partUri, ImageHash: hash, ImageOccurrenceOrdinal: imageOrdinal);
                    images.Add(new ParsedImage("", partUri, hash, imageOrdinal, locator,
                        MediaTypeFor(image.Extension), image.Data.LongLength));
                    blocks.Add(new ParsedBlock(blocks.Count, ParsedBlockKind.ImageAnchor, "", locator));
                    imageOrdinal++;
                    break;
                default:
                    blocks.Add(new ParsedBlock(blocks.Count, ParsedBlockKind.Other, "",
                        new SourceLocator(revision.SourceRevisionId, "/word/document.xml", bodyIndex)));
                    break;
            }
            bodyIndex++;
        }
        return new ParsedArtifact(revision.SourceRevisionId, DocParserVersion, blocks, images, warnings, false);
    }

    private static ParsedArtifact ParseTable(SourceRevisionSummary revision, string path)
    {
        var rows = DocumentText.Table(path);
        var header = rows.Count > 0 ? rows[0].ToList() : [];
        var data = rows.Skip(1).Select(r => (IReadOnlyList<string>)r.ToList()).ToList();
        var text = string.Join("\n", header.Concat(data.Select(r => string.Join(" | ", r))));
        var block = new ParsedBlock(0, ParsedBlockKind.Table, text,
            new SourceLocator(revision.SourceRevisionId, "/source", 0, TableIndex: 0, RawTextHash: Hash(text)),
            header, data);
        return new ParsedArtifact(revision.SourceRevisionId, TextParserVersion, [block], [],
            ["电子表格只读取第一个非空工作表；公式结果按 ClosedXML 读取值。"], true);
    }

    private static ParsedArtifact ParseText(SourceRevisionSummary revision, string path)
    {
        var text = DocumentText.Decode(File.ReadAllBytes(path)).Replace("\r\n", "\n").Replace('\r', '\n');
        var blocks = new List<ParsedBlock>();
        var paragraph = 0;
        foreach (var line in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var trimmed = line.TrimEnd();
            blocks.Add(new ParsedBlock(blocks.Count, ParsedBlockKind.Paragraph, trimmed,
                new SourceLocator(revision.SourceRevisionId, "/source", blocks.Count,
                    ParagraphIndex: paragraph, RawTextHash: Hash(trimmed))));
            paragraph++;
        }
        return new ParsedArtifact(revision.SourceRevisionId, TextParserVersion, blocks, [], [], true);
    }

    private static ParsedArtifact ParsePdf(SourceRevisionSummary revision, string path)
    {
        var text = DocumentText.Extract(path);
        var block = new ParsedBlock(0, ParsedBlockKind.Paragraph, text,
            new SourceLocator(revision.SourceRevisionId, "/pdf", 0, RawTextHash: Hash(text)));
        return new ParsedArtifact(revision.SourceRevisionId, "pdf-text-v1", [block], [],
            ["PDF 仅提取文字；页码未经过渲染核实，不写入定位。"], false);
    }

    private static ParsedArtifact ParseImage(SourceRevisionSummary revision, string path, string extension)
    {
        var bytes = File.ReadAllBytes(path);
        var hash = Hash(bytes);
        var locator = new SourceLocator(revision.SourceRevisionId, "/source", 0,
            ImagePartUri: "/source", ImageHash: hash, ImageOccurrenceOrdinal: 0);
        var image = new ParsedImage("", "/source", hash, 0, locator, MediaTypeFor(extension), bytes.LongLength);
        var block = new ParsedBlock(0, ParsedBlockKind.ImageAnchor, "", locator);
        return new ParsedArtifact(revision.SourceRevisionId, "image-v1", [block], [image],
            ["图片未运行 OCR；只有邻接说明可作为候选，不伪造按钮文字。"], true);
    }

    private static ParsedBlockKind Map(LocatedBlockKind kind) => kind switch
    {
        LocatedBlockKind.Table => ParsedBlockKind.Table,
        LocatedBlockKind.GroupHeading => ParsedBlockKind.GroupHeading,
        LocatedBlockKind.ImageAnchor => ParsedBlockKind.ImageAnchor,
        LocatedBlockKind.NavigationLine => ParsedBlockKind.NavigationLine,
        LocatedBlockKind.MissingLabel => ParsedBlockKind.MissingLabel,
        _ => ParsedBlockKind.Paragraph,
    };

    private static string MediaTypeFor(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".bmp" => "image/bmp",
        _ => "application/octet-stream",
    };

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
