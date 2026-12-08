
using System.Text.RegularExpressions;
using ManualStudio.Core.Model;

namespace ManualStudio.Core.Content;

/// <summary>
/// The plain text employees type a section in: a small Markdown subset over the text blocks, so a whole section is one
/// text box instead of one box per paragraph.
/// <list type="bullet">
/// <item>An empty line starts a new paragraph; lines without one stay in the same paragraph (a line break inside it).</item>
/// <item><c>## 小標題</c> is a subheading.</item>
/// <item><c>- 項目</c> lines form a list; <c>1. 項目</c> lines an ordered list.</item>
/// <item><c>&gt; 注意：…</c> lines form a notice; the word before the colon (說明/注意/警告/危險) is its level.</item>
/// <item><c>**粗體**</c> and <c>{變數}</c> keep their usual inline meaning.</item>
/// </list>
/// Tables, pictures and screens are not text and stay outside it.
/// </summary>
public static partial class BlockMarkdown
{
    private static readonly (NoticeLevel Level, string[] Words)[] NoticeWords =
    [
        (NoticeLevel.Note, ["說明", "说明"]),
        (NoticeLevel.Caution, ["注意"]),
        (NoticeLevel.Warning, ["警告"]),
        (NoticeLevel.Danger, ["危險", "危险"]),
    ];

    public static string NoticeWord(NoticeLevel level) => NoticeWords.First(n => n.Level == level).Words[0];

    /// <summary>Text blocks that can be written in the text box; other blocks keep their own editors.</summary>
    public static bool IsText(Block block) => block is ParagraphBlock or SubheadingBlock or ListBlock or NoticeBlock;

    public static string ToMarkdown(IEnumerable<Block> blocks) =>
        string.Join("\n\n", blocks.Select(ToMarkdown));

    private static string ToMarkdown(Block block) => block switch
    {
        ParagraphBlock p => p.Text.Replace("\r\n", "\n"),
        SubheadingBlock s => "## " + s.Text,
        ListBlock l => string.Join("\n", l.Items.Select((item, i) => (l.Ordered ? $"{i + 1}. " : "- ") + item)),
        NoticeBlock n => string.Join("\n", (NoticeWord(n.Level) + "：" + n.Text).Replace("\r\n", "\n").Split('\n').Select(line => "> " + line)),
        _ => throw new NotSupportedException(block.GetType().Name),
    };

    public static List<Block> Parse(string markdown)
    {
        var blocks = new List<Block>();
        var paragraph = new List<string>();
        ListBlock? list = null;
        var notice = new List<string>();

        void Flush()
        {
            if (paragraph.Count > 0)
                blocks.Add(new ParagraphBlock { Text = string.Join("\n", paragraph) });
            paragraph.Clear();
            if (list is not null)
                blocks.Add(list);
            list = null;
            if (notice.Count > 0)
            {
                var noticeBlock = ToNotice(notice);
                if (noticeBlock.Text.Length > 0)
                    blocks.Add(noticeBlock);
            }
            notice.Clear();
        }

        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0)
            {
                Flush();
                continue;
            }
            if (Heading().Match(trimmed) is { Success: true } heading)
            {
                Flush();
                var text = heading.Groups[1].Value.Trim();
                if (text.Length > 0)
                    blocks.Add(new SubheadingBlock { Text = text });
                continue;
            }
            var bullet = Bullet().Match(trimmed);
            var number = bullet.Success ? Match.Empty : Numbered().Match(trimmed);
            if (bullet.Success || number.Success)
            {
                var item = (bullet.Success ? bullet : number).Groups[1].Value.Trim();
                if (item.Length == 0)
                {
                    if (list is null)
                        Flush();
                    continue;
                }
                var ordered = number.Success;
                if (list is null || list.Ordered != ordered)
                {
                    Flush();
                    list = new ListBlock { Ordered = ordered };
                }
                list.Items.Add(item);
                continue;
            }
            if (trimmed.StartsWith('>'))
            {
                if (notice.Count == 0)
                    Flush();
                notice.Add(trimmed[1..].TrimStart());
                continue;
            }
            if (paragraph.Count == 0)
                Flush();
            paragraph.Add(line);
        }
        Flush();
        return blocks;
    }

    private static NoticeBlock ToNotice(List<string> lines)
    {
        var text = string.Join("\n", lines);
        foreach (var (level, words) in NoticeWords)
            foreach (var word in words)
                if (text.StartsWith(word + "：", StringComparison.Ordinal) || text.StartsWith(word + ":", StringComparison.Ordinal))
                    return new NoticeBlock { Level = level, Text = text[(word.Length + 1)..].TrimStart() };
        return new NoticeBlock { Level = NoticeLevel.Caution, Text = text };
    }

    [GeneratedRegex(@"^#{1,6}(?!#)\s*(.*)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^[-*•・](?:\s+(.*))?$")]
    private static partial Regex Bullet();

    // A decimal such as "0.5 MPa" is ordinary technical text, not item 0 of a list.
    [GeneratedRegex(@"^\d+(?:\.(?!\d)|[、)）])\s*(.*)$")]
    private static partial Regex Numbered();
}

/// <summary>What the formatting buttons do to the text box: pure functions over the text and the selection.</summary>
public static class MarkdownEditing
{
    public readonly record struct Result(string Text, int SelectionStart, int SelectionEnd);

    /// <summary>Wraps the selection in <c>**…**</c>, or removes the marks when it already is bold.</summary>
    public static Result Bold(string text, int start, int end)
    {
        (start, end) = Order(text, start, end);
        var selected = text[start..end];
        if (start >= 2 && end + 2 <= text.Length && text[(start - 2)..start] == "**" && text[end..(end + 2)] == "**")
            return new Result(text[..(start - 2)] + selected + text[(end + 2)..], start - 2, end - 2);
        if (selected.Length >= 4 && selected.StartsWith("**", StringComparison.Ordinal) && selected.EndsWith("**", StringComparison.Ordinal))
            return new Result(text[..start] + selected[2..^2] + text[end..], start, end - 4);
        return new Result(text[..start] + "**" + selected + "**" + text[end..], start + 2, end + 2);
    }

    public static Result Heading(string text, int start, int end) => ToggleLines(text, start, end, _ => "## ", "#");

    public static Result List(string text, int start, int end) => ToggleLines(text, start, end, _ => "- ", "-");

    /// <summary>Marks the lines as a notice; the first line also gets the level word.</summary>
    public static Result Notice(string text, int start, int end, NoticeLevel level = NoticeLevel.Caution) =>
        ToggleLines(text, start, end, first => first ? $"> {BlockMarkdown.NoticeWord(level)}：" : "> ", ">");

    /// <summary>Adds the prefix to every selected line, or removes it when all of them already have one of that kind.</summary>
    private static Result ToggleLines(string text, int start, int end, Func<bool, string> prefix, string marker)
    {
        (start, end) = Order(text, start, end);
        var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        var lineEnd = text.IndexOf('\n', end) is var e && e >= 0 ? e : text.Length;
        if (lineEnd > lineStart && text[lineEnd - 1] == '\r')
            lineEnd--;
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text[lineStart..lineEnd].Replace("\r\n", "\n").Split('\n');
        var filled = lines.Where(l => l.Trim().Length > 0).ToList();
        var remove = filled.Count > 0 && filled.All(l => HasMarker(l.TrimStart(), marker));
        var first = true;
        var replaced = string.Join(newline, lines.Select(line =>
        {
            // Empty lines inside a multi-line selection keep separating paragraphs.
            if (line.Trim().Length == 0 && lines.Length > 1) return line;
            var result = remove ? StripMarker(line) : prefix(first) + StripMarker(line);
            first = false;
            return result;
        }));
        return new Result(text[..lineStart] + replaced + text[lineEnd..], lineStart, lineStart + replaced.Length);
    }

    private static bool HasMarker(string trimmed, string marker) => marker switch
    {
        "-" => trimmed == "-" || trimmed.StartsWith("- ", StringComparison.Ordinal)
               || trimmed.StartsWith("* ", StringComparison.Ordinal)
               || trimmed.StartsWith("• ", StringComparison.Ordinal)
               || trimmed.StartsWith("・ ", StringComparison.Ordinal),
        _ => trimmed.StartsWith(marker, StringComparison.Ordinal),
    };

    private static string StripMarker(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith("#", StringComparison.Ordinal)) return trimmed.TrimStart('#').TrimStart();
        if (trimmed == "-") return "";
        if (trimmed.StartsWith("- ", StringComparison.Ordinal)
            || trimmed.StartsWith("* ", StringComparison.Ordinal)
            || trimmed.StartsWith("• ", StringComparison.Ordinal)
            || trimmed.StartsWith("・ ", StringComparison.Ordinal))
            return trimmed[2..];
        if (trimmed.StartsWith(">", StringComparison.Ordinal))
        {
            var rest = trimmed[1..].TrimStart();
            foreach (var word in new[] { "說明", "说明", "注意", "警告", "危險", "危险" })
                if (rest.StartsWith(word + "：", StringComparison.Ordinal) || rest.StartsWith(word + ":", StringComparison.Ordinal))
                    return rest[(word.Length + 1)..].TrimStart();
            return rest;
        }
        return line;
    }

    private static (int, int) Order(string text, int start, int end)
    {
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, 0, text.Length);
        return start <= end ? (start, end) : (end, start);
    }
}
