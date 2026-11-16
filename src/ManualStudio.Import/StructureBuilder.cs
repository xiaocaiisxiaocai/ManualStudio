using System.Text.RegularExpressions;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Language;

namespace ManualStudio.Import;

public sealed class ImportOptions
{
    /// <summary>Convert Simplified Chinese prose to Taiwan Traditional (labels and part lists get character conversion only).</summary>
    public bool ConvertToTaiwan { get; init; } = true;

    /// <summary>Replace model code, supply voltage and air pressure with variables.</summary>
    public bool DetectVariables { get; init; } = true;
}

/// <summary>
/// Turns the flat element stream of an old manual into sections and typed blocks: headings (styles, or numbering such as
/// "3.1.4" when the document has no heading styles), bullet and numbered lists, notices, sub-headings, tables, and HMI screens
/// written as "picture + 名稱：說明 lines".
/// </summary>
public static partial class StructureBuilder
{
    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)*)\s*[\.、．]?\s*(\S.*)$")]
    private static partial Regex NumberedHeading();

    [GeneratedRegex(@"^.{1,80}\t\s*\d+$")]
    private static partial Regex TocLine();

    [GeneratedRegex(@"^\s*[●•◆■▪・◇○□★☆\-–]\s*")]
    private static partial Regex Bullet();

    [GeneratedRegex(@"^\s*(?:[\(（]\d+[\)）]|\d+\s*[\)）]|\d+\s*[\.、．](?!\d))\s*")]
    private static partial Regex OrderedMarker();

    [GeneratedRegex(@"^\s*(?:caution|warning|danger|note)?\s*[!！]?\s*(注意|警告|危險|危险|小心)\s*[!！:：]?\s*$|^\s*(caution|warning|danger)\s*[!！:：]", RegexOptions.IgnoreCase)]
    private static partial Regex NoticeMarker();

    [GeneratedRegex(@"^([^：:]{1,24}?)\s*[：:]\s*(.+)$")]
    private static partial Regex ElementLine();

    private abstract record Item;
    private sealed record TextItem(DocParagraph Paragraph) : Item;
    private sealed record TableItem(DocTable Table) : Item;
    private sealed record ImageItem(string Asset) : Item;

    public static ImportedDocument Build(IReadOnlyList<DocElement> elements, string fileName, ImportOptions? options = null)
    {
        options ??= new ImportOptions();
        var document = new ImportedDocument { FileName = fileName };
        var paragraphs = elements.OfType<DocParagraph>().Where(p => !IsToc(p)).ToList();
        var useStyles = paragraphs.Count(p => p.HeadingLevel is >= 1 and <= 6) >= 3;

        var preamble = new ImportedSection { Level = 1, Title = "前言" };
        var stack = new List<ImportedSection>();
        var items = new Dictionary<ImportedSection, List<Item>> { [preamble] = [] };
        ImportedSection current = preamble;
        var imageCount = 0;

        foreach (var element in elements)
        {
            switch (element)
            {
                case DocParagraph p when IsToc(p) || IsContentsTitle(p.Text):
                    continue;
                case DocParagraph p when HeadingOf(p, useStyles) is { } heading:
                    var level = Math.Min(heading.Level, stack.Count + 1);
                    while (stack.Count >= level)
                        stack.RemoveAt(stack.Count - 1);
                    var section = new ImportedSection { Level = level, Title = heading.Title, OriginalNumber = heading.Number };
                    if (stack.Count == 0)
                        document.Sections.Add(section);
                    else
                        stack[^1].Children.Add(section);
                    stack.Add(section);
                    items[section] = [];
                    current = section;
                    break;
                case DocParagraph p:
                    items[current].Add(new TextItem(p));
                    break;
                case DocTable table:
                    items[current].Add(new TableItem(table));
                    break;
                case DocImage image:
                    var name = $"import-{++imageCount:D3}{image.Extension}";
                    document.Images[name] = (image.Data, image.Extension);
                    items[current].Add(new ImageItem(name));
                    break;
            }
        }

        if (items[preamble].Count > 0)
            document.Sections.Insert(0, preamble);
        foreach (var (section, list) in items)
        {
            if (options.ConvertToTaiwan)
                section.Title = ChineseConverter.Shared.ToTaiwan(section.Title);
            BuildBlocks(section, MergeSequentialTablePages(list), options, document);
        }
        if (options.DetectVariables)
            VariableDetector.Apply(document);
        return document;
    }

    private static bool IsToc(DocParagraph p) => p.IsToc || TocLine().IsMatch(p.Text);

    private static bool IsContentsTitle(string text) => text.Trim() is "目錄" or "目录" or "Contents" or "CONTENTS";

    private sealed record Heading(int Level, string Title, string? Number);

    private static Heading? HeadingOf(DocParagraph p, bool useStyles)
    {
        var text = p.Text.Replace('\n', ' ').Trim();
        var numbered = NumberedHeading().Match(text);
        if (useStyles)
        {
            if (p.HeadingLevel is not ({ } styled and >= 1 and <= 6))
                return null;
            return numbered.Success
                ? new Heading(styled, CleanTitle(numbered.Groups[2].Value), numbered.Groups[1].Value)
                : new Heading(styled, CleanTitle(text), null);
        }
        // No heading styles: a short numbered line without sentence punctuation is a heading.
        if (!numbered.Success || text.Length > 40 || text.EndsWith('。') || text.Contains('，') || OrderedMarker().IsMatch(text) && !numbered.Groups[1].Value.Contains('.'))
            return null;
        var number = numbered.Groups[1].Value;
        return new Heading(number.Split('.').Length, CleanTitle(numbered.Groups[2].Value), number);
    }

    private static string CleanTitle(string title) => title.Trim().TrimEnd('：', ':').Trim();

    /// <summary>
    /// The legacy .doc reader can split a numbered table at a page boundary. Rejoin only when the first column proves an
    /// uninterrupted numeric sequence (for example, row 6 followed by row 7); equal width or equal headers are not evidence.
    /// </summary>
    private static List<Item> MergeSequentialTablePages(List<Item> items)
    {
        var merged = new List<Item>();
        foreach (var item in items)
        {
            if (item is TableItem next && merged.LastOrDefault() is TableItem previous
                && IsSequentialContinuation(previous.Table, next.Table))
            {
                merged[^1] = new TableItem(new DocTable([.. previous.Table.Rows, .. next.Table.Rows]));
                continue;
            }
            merged.Add(item);
        }
        return merged;
    }

    private static bool IsSequentialContinuation(DocTable previous, DocTable next)
    {
        if (previous.Rows.Count < 2 || next.Rows.Count == 0 || Width(previous) != Width(next) || Width(previous) < 2)
            return false;
        var headerFirst = First(previous.Rows[0]);
        var previousFirst = First(previous.Rows[^1]);
        var nextFirst = First(next.Rows[0]);
        return !int.TryParse(headerFirst, out _)
            && int.TryParse(previousFirst, out var previousNumber)
            && int.TryParse(nextFirst, out var nextNumber)
            && nextNumber == previousNumber + 1;
    }

    private static int Width(DocTable table) => table.Rows.Count == 0 ? 0 : table.Rows.Max(r => r.Count);

    private static string First(IReadOnlyList<string> row) => row.Count == 0 ? "" : row[0].Trim();

    // ---------- blocks ----------

    private static void BuildBlocks(ImportedSection section, List<Item> items, ImportOptions options, ImportedDocument document)
    {
        string Prose(string text)
        {
            if (options.ConvertToTaiwan)
                text = ChineseConverter.Shared.ToTaiwan(text);
            return text;
        }

        // HMI labels and part lists are kept exactly as printed on the screen or in the ERP, even in Simplified.
        static string Literal(string text) => text;

        var minimumElements = IsScreenContext(section, document) ? 1 : 3;
        var i = 0;
        while (i < items.Count)
        {
            switch (items[i])
            {
                case ImageItem when TryScreen(items, i, Literal, Prose, minimumElements) is { } screen:
                    section.Blocks.Add(screen.Block);
                    section.Type = ModuleType.Screen;
                    i = screen.Next;
                    continue;
                case ImageItem image:
                    section.Blocks.Add(new ImageBlock { Asset = image.Asset });
                    if (section.Type == ModuleType.Text && items.All(x => x is ImageItem))
                        section.Type = ModuleType.Image;
                    break;
                case TableItem table:
                    var block = ToTable(table.Table, Literal, Prose, out var kind);
                    if (block.Rows.Count > 0 || block.Header.Count > 0)
                    {
                        section.Blocks.Add(block);
                        if (kind is { } type)
                            section.Type = type;
                    }
                    break;
                case TextItem text:
                    i = AddText(section, items, i, Prose);
                    continue;
            }
            i++;
        }
    }

    /// <summary>Consumes one paragraph (or a run of list items) and returns the next index.</summary>
    private static int AddText(ImportedSection section, List<Item> items, int i, Func<string, string> prose)
    {
        var paragraph = ((TextItem)items[i]).Paragraph;
        var text = paragraph.Text.Trim();

        if (NoticeMarker().IsMatch(text))
        {
            // "Caution! 注意!" introduces the next paragraph.
            var level = text.Contains("危") || text.Contains("danger", StringComparison.OrdinalIgnoreCase) ? NoticeLevel.Danger
                : text.Contains("警告") || text.Contains("warning", StringComparison.OrdinalIgnoreCase) ? NoticeLevel.Warning
                : NoticeLevel.Caution;
            var body = NoticeMarker().Replace(text, "").Trim();
            var next = i + 1;
            if (body.Length == 0 && next < items.Count && items[next] is TextItem following)
            {
                body = following.Paragraph.Text.Trim();
                next++;
            }
            if (body.Length > 0)
                section.Blocks.Add(new NoticeBlock { Level = level, Text = prose(body) });
            return next;
        }

        // A short line ending with a colon introduces what follows, even when Word numbered it.
        if (text.Length <= 24 && (text.EndsWith('：') || text.EndsWith(':')) && !Bullet().IsMatch(text))
        {
            section.Blocks.Add(new SubheadingBlock { Text = prose(OrderedMarker().Replace(text, "")).TrimEnd('：', ':') + "：" });
            return i + 1;
        }

        if (Bullet().IsMatch(text) || OrderedMarker().IsMatch(text) || paragraph.IsListItem)
        {
            // Lists numbered by Word and lists with typed markers ("1）") are kept apart.
            var typed = OrderedMarker().IsMatch(text);
            var ordered = typed || (paragraph.IsListItem && !Bullet().IsMatch(text));
            var list = new ListBlock { Ordered = ordered };
            var j = i;
            while (j < items.Count && items[j] is TextItem item)
            {
                var line = item.Paragraph.Text.Trim();
                var isItem = ordered
                    ? (typed ? OrderedMarker().IsMatch(line) : item.Paragraph.IsListItem && !Bullet().IsMatch(line) && !OrderedMarker().IsMatch(line))
                    : Bullet().IsMatch(line);
                if (isItem && line.Length <= 24 && (line.EndsWith('：') || line.EndsWith(':')))
                    break;
                if (isItem)
                    list.Items.Add(prose(Bullet().Replace(OrderedMarker().Replace(line, ""), "").Trim()));
                else if (list.Items.Count > 0 && IsContinuation(line))
                    list.Items[^1] = list.Items[^1] + prose(line);
                else
                    break;
                j++;
            }
            if (list.Items.Count > 0)
            {
                section.Blocks.Add(list);
                return j;
            }
        }

        var converted = prose(text);
        if (converted.Length <= 24 && (converted.EndsWith('：') || converted.EndsWith(':')))
            section.Blocks.Add(new SubheadingBlock { Text = converted.TrimEnd('：', ':') + "：" });
        else
            section.Blocks.Add(new ParagraphBlock { Text = converted });
        return i + 1;
    }

    /// <summary>Line-wrapped text in old documents: a short fragment without its own marker that ends a sentence.</summary>
    private static bool IsContinuation(string line) =>
        line.Length <= 30 && !line.Contains('：') && !line.Contains(':') && (line.EndsWith('。') || line.EndsWith('）'));

    [GeneratedRegex("畫面|画面|頁面|页面|介面|界面|接口|HMI", RegexOptions.IgnoreCase)]
    private static partial Regex ScreenWords();

    /// <summary>Sections about the HMI (by their own or a parent's title) accept screens with a single explained element.</summary>
    private static bool IsScreenContext(ImportedSection section, ImportedDocument document)
    {
        if (ScreenWords().IsMatch(section.Title))
            return true;
        var parent = document.AllSections().FirstOrDefault(s => s.Children.Contains(section));
        return parent is not null && ScreenWords().IsMatch(parent.Title);
    }

    private sealed record ScreenResult(ScreenBlock Block, int Next);

    /// <summary>A picture followed by "名稱：說明" lines is an HMI screen; short lines in between are groups.</summary>
    private static ScreenResult? TryScreen(List<Item> items, int index, Func<string, string> literal, Func<string, string> prose, int minimumElements)
    {
        var asset = ((ImageItem)items[index]).Asset;
        var j = index + 1;
        // Several pictures in a row (e.g. two alarm pages): describe the last one, keep the others as plain images.
        var elements = new List<ScreenElement>();
        var notes = new List<string>();
        string? group = null;
        var lines = 0;
        while (j < items.Count && items[j] is TextItem item)
        {
            var text = item.Paragraph.Text.Trim();
            // Old manuals often list several 「名稱：說明」 lines in one paragraph, separated by line breaks.
            var lineBreaks = ElementLines(text);
            if (lineBreaks is not null)
            {
                foreach (var (name, explanation) in lineBreaks)
                {
                    var described = prose(explanation);
                    elements.Add(new ScreenElement { Label = literal(name), Description = described, Group = group, Kind = KindOf(described) });
                    lines++;
                }
                j++;
                continue;
            }
            var match = ElementLine().Match(text);
            if (match.Success && !text.StartsWith("警報頁面") && !text.StartsWith("警报页面"))
            {
                var label = literal(match.Groups[1].Value.Trim());
                var description = prose(match.Groups[2].Value.Trim());
                elements.Add(new ScreenElement { Label = label, Description = description, Group = group, Kind = KindOf(description) });
                lines++;
            }
            else if (text.Length <= 12 && !text.EndsWith('。'))
            {
                group = literal(text);
            }
            else if (elements.Count == 0)
            {
                notes.Add(prose(text));
            }
            else
            {
                break;
            }
            j++;
        }
        if (lines < minimumElements)
            return null;
        var block = new ScreenBlock { Asset = asset, Elements = elements };
        if (notes.Count > 0)
            block.Caption = string.Join(" ", notes);
        // Drop a group that was really the screen title (it labels every element and nothing else).
        if (elements.All(e => e.Group == elements[0].Group))
            foreach (var element in elements)
                element.Group = null;
        return new ScreenResult(block, j);
    }

    /// <summary>
    /// The 「名稱：說明」 pairs of a paragraph made only of such lines separated by line breaks (two or more lines);
    /// null for anything else, so a paragraph is never half taken.
    /// </summary>
    public static IReadOnlyList<(string Label, string Description)>? ElementLines(string text)
    {
        var lines = text.Split(['\n', '\r', '\v'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2)
            return null;
        var pairs = new List<(string, string)>();
        foreach (var line in lines)
        {
            var match = ElementLine().Match(line);
            if (!match.Success || line.StartsWith("警報頁面") || line.StartsWith("警报页面"))
                return null;
            pairs.Add((match.Groups[1].Value.Trim(), match.Groups[2].Value.Trim()));
        }
        return pairs;
    }

    /// <summary>A single 「名稱：說明」 line, for text that has to be read like the old manual's screen lines.</summary>
    public static (string Label, string Description)? ElementLineOf(string line)
    {
        var text = line.Trim();
        var match = ElementLine().Match(text);
        return match.Success && !text.StartsWith("警報頁面") && !text.StartsWith("警报页面")
            ? (match.Groups[1].Value.Trim(), match.Groups[2].Value.Trim()) : null;
    }

    public static ElementKind KindOf(string description) => description switch
    {
        _ when description.Contains("開啟或關閉") || description.Contains("開啟/關閉") || (description.Contains("切換") && description.Contains("模式")) => ElementKind.Toggle,
        _ when description.Contains("進入") && (description.Contains("頁面") || description.Contains("畫面")) => ElementKind.Navigation,
        _ when description.Contains("燈") => ElementKind.Lamp,
        _ when description.StartsWith("此處顯示") || description.StartsWith("此處可查看") || description.StartsWith("顯示") => ElementKind.Display,
        _ when description.StartsWith("此處設定") || description.StartsWith("此處可設定") => ElementKind.Input,
        _ => ElementKind.Button,
    };

    private static TableBlock ToTable(DocTable table, Func<string, string> literal, Func<string, string> prose, out ModuleType? kind)
    {
        var rows = table.Rows.Select(r => r.ToList()).Where(r => r.Any(c => c.Trim().Length > 0)).ToList();
        var width = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        // Drop columns that are empty below the header (e.g. an unused "Un" column).
        var keep = Enumerable.Range(0, width).Where(c => rows.Skip(1).Any(r => c < r.Count && r[c].Trim().Length > 0) || rows.Count == 1).ToList();
        rows = rows.Select(r => keep.Select(c => c < r.Count ? r[c].Trim() : "").ToList()).ToList();

        var header = rows.Count > 1 ? rows[0] : [];
        var headerText = string.Join(" ", header);
        var isPartList = headerText.Contains("編碼") || headerText.Contains("编码") || headerText.Contains("料號") || headerText.Contains("料号");
        kind = isPartList ? ModuleType.Bom
            : headerText.Contains("故障") ? ModuleType.FaultTable
            : (headerText.Contains("顏色") || headerText.Contains("颜色")) && (headerText.Contains("狀態") || headerText.Contains("状态")) ? ModuleType.SignalLight
            : headerText.Contains("保養") || headerText.Contains("保养") ? ModuleType.Maintenance
            : null;
        // Part descriptions are data: convert characters only, never rewrite wording or detect variables.
        var convert = isPartList ? literal : prose;
        return new TableBlock
        {
            Header = header.Select(convert).ToList(),
            Rows = rows.Skip(header.Count > 0 ? 1 : 0).Select(r => r.Select(convert).ToList()).ToList(),
        };
    }
}
