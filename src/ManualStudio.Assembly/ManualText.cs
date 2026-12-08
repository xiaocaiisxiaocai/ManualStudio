using System.Text;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Core.Text;

namespace ManualStudio.Assembly;

/// <summary>Manual content as plain text: for the AI and for comparing versions.</summary>
public static class ManualText
{
    /// <summary>Sections with content as (heading, text), BOM tables excluded (the mechanism list stands for them).</summary>
    public static IReadOnlyList<(string Heading, string Text)> Sections(RenderedManual manual) =>
        manual.AllSections()
            .Where(s => s.ModuleType != ModuleType.Bom && s.Blocks.Count > 0)
            .Select(s => (s.EffectiveHeading, Of(s.Blocks)))
            .ToList();

    public static string Of(IEnumerable<Block> blocks)
    {
        var text = new StringBuilder();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case SubheadingBlock subheading:
                    text.Append("【").Append(Plain(subheading.Text)).Append("】\n");
                    break;
                case ParagraphBlock paragraph:
                    text.Append(Plain(paragraph.Text)).Append('\n');
                    break;
                case ListBlock list:
                    for (var i = 0; i < list.Items.Count; i++)
                        text.Append(list.Ordered ? $"{i + 1}. " : "- ").Append(Plain(list.Items[i])).Append('\n');
                    break;
                case NoticeBlock notice:
                    text.Append(notice.Level switch
                    {
                        NoticeLevel.Danger => "【危險】",
                        NoticeLevel.Warning => "【警告】",
                        NoticeLevel.Caution => "【注意】",
                        _ => "【說明】",
                    }).Append(Plain(notice.Text)).Append('\n');
                    break;
                case TableBlock table:
                    if (table.Header.Count > 0)
                        text.Append(string.Join(" | ", table.Header.Select(Plain))).Append('\n');
                    foreach (var row in table.Rows)
                        text.Append(string.Join(" | ", row.Select(Plain))).Append('\n');
                    break;
                case ImageBlock image:
                    text.Append("[圖片").Append(image.Caption is { Length: > 0 } caption ? "：" + Plain(caption) : "").Append("]\n");
                    break;
                case ScreenBlock screen:
                    text.Append("[畫面").Append(screen.Caption is { Length: > 0 } title ? "：" + Plain(title) : "").Append("]\n");
                    for (var i = 0; i < screen.Elements.Count; i++)
                    {
                        var element = screen.Elements[i];
                        text.Append($"{i + 1}. ")
                            .Append(element.Group is { Length: > 0 } group ? $"（{group}）" : "")
                            .Append(element.Label).Append("：").Append(Plain(element.Description)).Append('\n');
                    }
                    break;
            }
        }
        return text.ToString().TrimEnd();
    }

    /// <summary>
    /// Validate review evidence against the same representation sent to the model, including list numbers, table
    /// separators and removed bold syntax. Only line endings are normalized; invented wording is never fuzzy-matched.
    /// </summary>
    public static bool ContainsQuote(IEnumerable<Block> blocks, string quote) =>
        !string.IsNullOrWhiteSpace(quote)
        && NormalizeLineEndings(Of(blocks)).Contains(NormalizeLineEndings(quote.Trim()), StringComparison.Ordinal);

    private static string NormalizeLineEndings(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string Plain(string text) => NormalizeLineEndings(InlineText.StripMarkup(text)).Replace("\n", " / ");
}
