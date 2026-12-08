using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace ManualStudio.Import.Word;

/// <summary>
/// Reads the main text of a Word 97–2003 (.doc) file into <see cref="DocElement"/>s without Office or LibreOffice:
/// piece table for text, paragraph properties (style, outline level, table cell/row marks), the style sheet for heading and
/// TOC styles, and inline pictures (PNG/JPEG) from the Data stream. Field instructions are dropped, field results kept.
/// Floating drawings and metafile pictures are not extracted.
/// </summary>
public static partial class WordBinaryReader
{
    private static readonly Encoding Windows1252 = CreateWindows1252();
    // Text also needs a per-character file-offset index and parsed elements. Bound the claimed text independently of
    // the outer .doc size: the FIB can claim billions of characters even in a tiny compound file.
    private const uint MaxTextCharacters = 16_000_000;

    internal sealed record ParagraphProps(int Istd, bool InTable, bool RowEnd, int? OutlineLevel, bool IsListItem);

    internal sealed record Run(uint FcStart, uint FcEnd, ParagraphProps? Paragraph, uint? PictureOffset);

    internal sealed record Style(int Sti, string Name);

    [GeneratedRegex(@"^(heading|標題|标题)\s*(\d)$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingStyleName();

    public static IReadOnlyList<DocElement> Read(byte[] file)
    {
        var compound = CompoundFile.Open(file);
        var word = compound.GetStream("WordDocument") ?? throw new InvalidDataException("找不到 WordDocument 資料流。");
        if (word.Length < 68)
            throw new InvalidDataException("Word 文件头长度不足，文件可能已损坏。");
        if (U16(word, 0) != 0xA5EC)
            throw new InvalidDataException("不是有效的 Word 文件。");
        var flags = U16(word, 0x0A);
        if ((flags & 0x0100) != 0)
            throw new InvalidDataException("文件已加密，無法讀取。請在 Word 中移除密碼後再匯入。");
        var table = compound.GetStream((flags & 0x0200) != 0 ? "1Table" : "0Table") ?? throw new InvalidDataException("找不到表格資料流。");
        var data = compound.GetStream("Data") ?? [];

        // FIB: variable-length blocks, then FibRgFcLcb pairs.
        var csw = U16(word, 32);
        var cslwOffset = 34 + csw * 2;
        if (cslwOffset + 2 > word.Length)
            throw new InvalidDataException("Word 文件头索引区越界，文件可能已损坏。");
        var cslw = U16(word, cslwOffset);
        var longsOffset = cslwOffset + 2;
        var fcLcbOffset = longsOffset + cslw * 4 + 2;
        if (longsOffset + 16 > word.Length || fcLcbOffset < 0 || fcLcbOffset > word.Length)
            throw new InvalidDataException("Word 文件头结构越界，文件可能已损坏。");
        var ccpText = U32(word, longsOffset + 12);
        (int Fc, int Lcb) FcLcb(int index)
        {
            var pos = (long)fcLcbOffset + (long)index * 8;
            if (pos < 0 || pos + 8 > word.Length)
                throw new InvalidDataException("Word 文件头偏移表越界，文件可能已损坏。");
            var fc = U32(word, (int)pos);
            var lcb = U32(word, (int)pos + 4);
            if (fc > int.MaxValue || lcb > int.MaxValue)
                throw new InvalidDataException("Word 文件头偏移值无效，文件可能已损坏。");
            return ((int)fc, (int)lcb);
        }

        var styles = ReadStyles(table, FcLcb(1));
        var (text, fcs) = ReadText(word, table, FcLcb(33), ccpText);
        var paragraphRuns = ReadPapx(word, table, FcLcb(13));
        var characterRuns = ReadChpx(word, table, FcLcb(12));

        return BuildElements(text, fcs, paragraphRuns, characterRuns, styles, data);
    }

    // ---------- text ----------

    private static (string Text, uint[] Fcs) ReadText(byte[] word, byte[] table, (int Fc, int Lcb) clxPosition, uint ccpText)
    {
        if (ccpText > MaxTextCharacters)
            // An intentional resource-limit rejection must not launch LibreOffice as a parse fallback. The outer
            // reader retries malformed input (InvalidDataException), but propagates IOException to the import UI.
            throw new IOException($"Word 正文超过 {MaxTextCharacters:N0} 字符上限，请先拆分文件再导入。");
        if (clxPosition.Fc < 0 || clxPosition.Lcb < 0
            || clxPosition.Fc > table.Length || clxPosition.Lcb > table.Length - clxPosition.Fc)
            throw new InvalidDataException("Word 文字索引超出实际资料流，文件可能已损坏。");
        var clx = table.AsSpan(clxPosition.Fc, clxPosition.Lcb);
        var i = 0;
        while (i < clx.Length && clx[i] == 1)
        {
            if (clx.Length - i < 3)
                throw new InvalidDataException("Word 文字索引不完整。");
            var skip = 3 + BinaryPrimitives.ReadUInt16LittleEndian(clx[(i + 1)..]);
            if (skip > clx.Length - i)
                throw new InvalidDataException("Word 文字索引不完整。");
            i += skip;
        }
        if (clx.Length - i < 5 || clx[i] != 2)
            throw new InvalidDataException("無法讀取文件的文字索引（piece table）。");
        var declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(clx[(i + 1)..]);
        if (declaredLength < 4 || declaredLength > (uint)(clx.Length - i - 5) || (declaredLength - 4) % 12 != 0)
            throw new InvalidDataException("Word 文字索引长度无效或超过实际资料流。");
        var lcb = (int)declaredLength;
        var plc = clx.Slice(i + 5, lcb);
        var n = (lcb - 4) / 12;

        // Validate the main-text pieces before allocating from ccpText. Checking only the final CP is insufficient:
        // a forged piece can claim the whole text while its bytes lie outside WordDocument. Physical ranges may be
        // reused by legitimate pieces, so validate every range rather than requiring ccpText <= word.Length.
        uint covered = 0;
        if (BinaryPrimitives.ReadUInt32LittleEndian(plc) != 0)
            throw new InvalidDataException("Word 文字索引必须从正文起点开始。");
        for (var k = 0; k < n && covered < ccpText; k++)
        {
            var cpStart = BinaryPrimitives.ReadUInt32LittleEndian(plc[(4 * k)..]);
            var cpEnd = BinaryPrimitives.ReadUInt32LittleEndian(plc[(4 * (k + 1))..]);
            if (cpStart != covered || cpEnd <= cpStart)
                throw new InvalidDataException("Word 文字索引顺序无效。");
            var fc = BinaryPrimitives.ReadUInt32LittleEndian(plc[(4 * (n + 1) + 8 * k + 2)..]);
            var compressed = (fc & 0x40000000) != 0;
            var count = Math.Min(cpEnd - cpStart, ccpText - covered);
            var start = compressed ? (fc & 0x3FFFFFFF) / 2 : fc;
            var byteCount = (ulong)count * (compressed ? 1u : 2u);
            if ((compressed && (fc & 1) != 0) || (ulong)start + byteCount > (ulong)word.Length)
                throw new InvalidDataException("Word 正文长度或位置超出实际资料流。");
            covered += count;
        }
        if (covered != ccpText)
            throw new InvalidDataException("Word 文字索引未包含声明的完整正文。");

        var characterCount = (int)ccpText;
        var text = new StringBuilder(Math.Min(characterCount, 64 * 1024));
        var fcs = new uint[characterCount];
        var written = 0;
        for (var k = 0; k < n && written < characterCount; k++)
        {
            var cpStart = BinaryPrimitives.ReadUInt32LittleEndian(plc[(4 * k)..]);
            var cpEnd = BinaryPrimitives.ReadUInt32LittleEndian(plc[(4 * (k + 1))..]);
            var fc = BinaryPrimitives.ReadUInt32LittleEndian(plc[(4 * (n + 1) + 8 * k + 2)..]);
            var compressed = (fc & 0x40000000) != 0;
            var count = (int)Math.Min(cpEnd - cpStart, (uint)(characterCount - written));
            if (compressed)
            {
                var start = (int)((fc & 0x3FFFFFFF) / 2);
                for (var j = 0; j < count; j++)
                {
                    text.Append(Cp1252(word[start + j]));
                    fcs[written++] = (uint)(start + j);
                }
            }
            else
            {
                text.Append(Encoding.Unicode.GetString(word, (int)fc, count * 2));
                for (var j = 0; j < count; j++)
                    fcs[written++] = (uint)(fc + 2 * j);
            }
        }
        return (text.ToString(), fcs);
    }

    private static Encoding CreateWindows1252()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252);
    }

    private static char Cp1252(byte b) => Windows1252.GetChars([b])[0];

    // ---------- styles ----------

    private static Dictionary<int, Style> ReadStyles(byte[] table, (int Fc, int Lcb) position)
    {
        var styles = new Dictionary<int, Style>();
        if (position.Fc < 0 || position.Lcb < 6 || position.Fc > table.Length || position.Lcb > table.Length - position.Fc)
            return styles;
        var stsh = table.AsSpan(position.Fc, position.Lcb);
        var cbStshi = BinaryPrimitives.ReadUInt16LittleEndian(stsh);
        var cstd = BinaryPrimitives.ReadUInt16LittleEndian(stsh[2..]);
        var cbBase = BinaryPrimitives.ReadUInt16LittleEndian(stsh[4..]);
        var pos = 2 + cbStshi;
        for (var istd = 0; istd < cstd && pos + 2 <= stsh.Length; istd++)
        {
            var cbStd = BinaryPrimitives.ReadUInt16LittleEndian(stsh[pos..]);
            pos += 2;
            if (cbStd > 0 && pos + cbStd <= stsh.Length)
            {
                var std = stsh.Slice(pos, cbStd);
                var sti = BinaryPrimitives.ReadUInt16LittleEndian(std) & 0x0FFF;
                var name = "";
                if (cbBase + 2 <= cbStd)
                {
                    var cch = BinaryPrimitives.ReadUInt16LittleEndian(std[cbBase..]);
                    if (cbBase + 2 + cch * 2 <= cbStd)
                        name = Encoding.Unicode.GetString(std.Slice(cbBase + 2, cch * 2));
                }
                styles[istd] = new Style(sti, name);
            }
            pos += cbStd;
        }
        return styles;
    }

    private static int? HeadingLevel(Style? style)
    {
        if (style is null)
            return null;
        if (style.Sti is >= 1 and <= 9)
            return style.Sti;
        var match = HeadingStyleName().Match(style.Name.Trim());
        return match.Success ? int.Parse(match.Groups[2].Value) : null;
    }

    private static bool IsTocStyle(Style? style) =>
        style is not null && (style.Sti is >= 19 and <= 27
            || style.Name.StartsWith("toc", StringComparison.OrdinalIgnoreCase)
            || style.Name.StartsWith("目錄") || style.Name.StartsWith("目录"));

    // ---------- formatted disk pages ----------

    private static IEnumerable<(uint Start, uint End, byte[] Page, int Index, int Count)> FkpRuns(byte[] word, byte[] table, (int Fc, int Lcb) position)
    {
        if (position.Fc < 0 || position.Lcb < 4 || position.Fc > table.Length || position.Lcb > table.Length - position.Fc)
            yield break;
        var plc = table.AsSpan(position.Fc, position.Lcb).ToArray();
        var n = (position.Lcb - 4) / 8;
        for (var k = 0; k < n; k++)
        {
            var pn = (int)(BinaryPrimitives.ReadUInt32LittleEndian(plc.AsSpan(4 * (n + 1) + 4 * k)) & 0x3FFFFF);
            if (pn < 0 || (long)(pn + 1) * 512 > word.Length)
                continue;
            var page = word.AsSpan(pn * 512, 512).ToArray();
            int count = page[511];
            if (4 * (count + 1) > 511)
                continue;
            for (var r = 0; r < count; r++)
                yield return (BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(4 * r)),
                    BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(4 * (r + 1))), page, r, count);
        }
    }

    private static List<Run> ReadPapx(byte[] word, byte[] table, (int Fc, int Lcb) position)
    {
        var runs = new List<Run>();
        foreach (var (start, end, page, r, count) in FkpRuns(word, table, position))
        {
            var entryOffset = 4 * (count + 1) + 13 * r;
            if (entryOffset >= 511)
                continue;
            var bOffset = page[entryOffset];
            var props = new ParagraphProps(0, false, false, null, false);
            if (bOffset != 0)
            {
                var p = bOffset * 2;
                if (p >= 510)
                    continue;
                int length, dataStart;
                if (page[p] == 0)
                {
                    length = 2 * page[p + 1];
                    dataStart = p + 2;
                }
                else
                {
                    length = 2 * page[p] - 1;
                    dataStart = p + 1;
                }
                if (dataStart < 511)
                {
                    length = Math.Min(length, 511 - dataStart);
                    if (length >= 2)
                    {
                        var istd = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(dataStart));
                        var sprms = Sprms(page.AsSpan(dataStart + 2, length - 2));
                        props = new ParagraphProps(
                            istd,
                            sprms.TryGetValue(0x2416, out var inTable) && inTable[0] != 0,
                            sprms.TryGetValue(0x2417, out var ttp) && ttp[0] != 0,
                            sprms.TryGetValue(0x2640, out var outline) && outline[0] < 9 ? outline[0] + 1 : null,
                            sprms.TryGetValue(0x460B, out var ilfo) && BinaryPrimitives.ReadUInt16LittleEndian(ilfo) > 0);
                    }
                }
            }
            runs.Add(new Run(start, end, props, null));
        }
        return runs.OrderBy(x => x.FcStart).ToList();
    }

    private static List<Run> ReadChpx(byte[] word, byte[] table, (int Fc, int Lcb) position)
    {
        var runs = new List<Run>();
        foreach (var (start, end, page, r, count) in FkpRuns(word, table, position))
        {
            var entryOffset = 4 * (count + 1) + r;
            if (entryOffset >= 511)
                continue;
            var offset = page[entryOffset] * 2;
            if (offset == 0 || offset >= 510)
                continue;
            var cb = page[offset];
            var sprms = Sprms(page.AsSpan(offset + 1, Math.Min(cb, 511 - offset - 1)));
            if (sprms.TryGetValue(0x6A03, out var location) && location.Length >= 4)
                runs.Add(new Run(start, end, null, BinaryPrimitives.ReadUInt32LittleEndian(location)));
        }
        return runs.OrderBy(x => x.FcStart).ToList();
    }

    /// <summary>Parses a grpprl into opcode → operand. Later occurrences win.</summary>
    private static Dictionary<ushort, byte[]> Sprms(ReadOnlySpan<byte> grpprl)
    {
        var result = new Dictionary<ushort, byte[]>();
        var i = 0;
        while (i + 2 <= grpprl.Length)
        {
            var op = BinaryPrimitives.ReadUInt16LittleEndian(grpprl[i..]);
            i += 2;
            int size;
            switch (op >> 13)
            {
                case 0 or 1: size = 1; break;
                case 2 or 4 or 5: size = 2; break;
                case 3: size = 4; break;
                case 7: size = 3; break;
                default:
                    if (i >= grpprl.Length)
                        return result;
                    // sprmTDefTable carries a 2-byte length; other variable operands a 1-byte length.
                    size = op == 0xD608 && i + 2 <= grpprl.Length
                        ? BinaryPrimitives.ReadUInt16LittleEndian(grpprl[i..]) + 1
                        : grpprl[i] + 1;
                    break;
            }
            if (i + size > grpprl.Length)
                break;
            result[op] = grpprl.Slice(i, size).ToArray();
            i += size;
        }
        return result;
    }

    private static Run? Find(List<Run> runs, uint fc)
    {
        int lo = 0, hi = runs.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (fc < runs[mid].FcStart)
                hi = mid - 1;
            else if (fc >= runs[mid].FcEnd)
                lo = mid + 1;
            else
                return runs[mid];
        }
        return null;
    }

    // ---------- pictures ----------

    /// <summary>Finds the first PNG or JPEG blip inside the picture record at <paramref name="offset"/> of the Data stream.</summary>
    private static DocImage? ReadPicture(byte[] data, uint offset)
    {
        if ((long)offset + 4 > data.Length)
            return null;
        var length = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)offset)), (long)data.Length - offset);
        var region = data.AsSpan((int)offset, length);
        for (var i = 0; i + 8 <= region.Length; i++)
        {
            var type = BinaryPrimitives.ReadUInt16LittleEndian(region[(i + 2)..]);
            var extension = type switch
            {
                0xF01D or 0xF02A => ".jpg",
                0xF01E => ".png",
                _ => null,
            };
            if (extension is null)
                continue;
            var instance = BinaryPrimitives.ReadUInt16LittleEndian(region[i..]) >> 4;
            var recordLength = BinaryPrimitives.ReadUInt32LittleEndian(region[(i + 4)..]);
            var uids = (instance & 1) == 1 ? 2 : 1;
            var start = (long)i + 8 + 16 * uids + 1;
            var end = (long)i + 8 + recordLength;
            if (recordLength == 0 || end > region.Length || start >= end)
                continue;
            var bytes = region[(int)start..(int)end];
            var valid = extension == ".png"
                ? bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == (byte)'P'
                : bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8;
            if (valid)
                return new DocImage(bytes.ToArray(), extension);
        }
        return null;
    }

    // ---------- assembly ----------

    internal static List<DocElement> BuildElements(string text, uint[] fcs, List<Run> paragraphRuns, List<Run> characterRuns,
        Dictionary<int, Style> styles, byte[] data)
    {
        var elements = new List<DocElement>();
        var current = new StringBuilder();
        var pendingImages = new List<DocImage>();
        var tableImages = new List<DocImage>();
        var cellParagraphs = new List<string>();
        var row = new List<string>();
        var rows = new List<IReadOnlyList<string>>();
        var fields = new Stack<bool>(); // true once the field's result part started

        void FlushTable()
        {
            if (row.Count > 0)
            {
                rows.Add(row.ToList());
                row.Clear();
            }
            if (rows.Count > 0)
            {
                elements.Add(new DocTable(rows.ToList()));
                rows.Clear();
            }
            if (tableImages.Count > 0)
            {
                elements.AddRange(tableImages);
                tableImages.Clear();
            }
        }

        for (var cp = 0; cp < text.Length; cp++)
        {
            var c = text[cp];
            switch (c)
            {
                case '\x13':
                    fields.Push(false);
                    continue;
                case '\x14':
                    if (fields.Count > 0)
                    {
                        fields.Pop();
                        fields.Push(true);
                    }
                    continue;
                case '\x15':
                    if (fields.Count > 0)
                        fields.Pop();
                    continue;
            }
            var paragraphMark = c is '\r' or '\x07';
            if (!paragraphMark && fields.Any(inResult => !inResult))
                continue;

            switch (c)
            {
                case '\x01':
                    if (Find(characterRuns, fcs[cp])?.PictureOffset is uint location && ReadPicture(data, location) is { } image)
                        pendingImages.Add(image);
                    continue;
                case '\x0b':
                    current.Append('\n');
                    continue;
                case '\x1e':
                    current.Append('-');
                    continue;
                case '\t':
                    current.Append('\t');
                    continue;
                case '\r' or '\x07':
                    break;
                default:
                    if (c >= ' ')
                        current.Append(c);
                    continue;
            }

            var props = Find(paragraphRuns, fcs[cp])?.Paragraph ?? new ParagraphProps(0, c == '\x07', false, null, false);
            var paragraphText = current.ToString().Trim();
            current.Clear();

            if (c == '\x07' || props.InTable)
            {
                if (c == '\r')
                {
                    cellParagraphs.Add(paragraphText);
                    continue;
                }
                if (props.RowEnd)
                {
                    if (row.Count > 0)
                        rows.Add(row.ToList());
                    row.Clear();
                }
                else
                {
                    cellParagraphs.Add(paragraphText);
                    row.Add(string.Join("\n", cellParagraphs.Where(p => p.Length > 0)));
                }
                cellParagraphs.Clear();
                if (pendingImages.Count > 0)
                {
                    // Preserve inline images inside tables right after the table, matching DocxReader.
                    tableImages.AddRange(pendingImages);
                    pendingImages.Clear();
                }
                continue;
            }

            FlushTable();
            elements.AddRange(pendingImages);
            pendingImages.Clear();
            if (paragraphText.Length == 0)
                continue;
            var style = styles.GetValueOrDefault(props.Istd);
            elements.Add(new DocParagraph(paragraphText, HeadingLevel(style) ?? props.OutlineLevel, props.IsListItem, IsTocStyle(style)));
        }
        FlushTable();
        elements.AddRange(pendingImages);
        return elements;
    }

    private static ushort U16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));

    private static uint U32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
}
