using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using ManualStudio.Core.Text;

namespace ManualStudio.Translation;

/// <summary>
/// Converts block text to the HTML sent to machine translation and back. Placeholders (<c>{電源}</c>), 【待確認】 markers and
/// do-not-translate terms are wrapped in <c>&lt;span translate="no"&gt;</c>; <c>**bold**</c> becomes <c>&lt;b&gt;</c>; line breaks become <c>&lt;br&gt;</c>.
/// </summary>
public static partial class HtmlProtection
{
    private const string NoTranslateOpen = "<span translate=\"no\">";

    [GeneratedRegex(@"\{[^{}\r\n]{1,40}\}|【待確認】")]
    private static partial Regex Protected();

    // Case-insensitive and attribute-order tolerant on purpose: Google re-cases the attribute in some languages
    // (`<span Translate="no">`, seen with Thai). A strict pattern misses those spans and then strips them as generic
    // tags, so the placeholder or term they protected would lose its meaning.
    [GeneratedRegex("""<span\b[^>]*\btranslate\s*=\s*["']?no["']?[^>]*>(.*?)</span>""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex NoTranslateSpan();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"</?b>", RegexOptions.IgnoreCase)]
    private static partial Regex BoldTag();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex AnyTag();

    public static string ToHtml(string text, IReadOnlyCollection<string> doNotTranslate)
    {
        // Mark protected spans with private-use characters first, so escaping and term matching cannot touch them.
        var keep = new List<string>();
        string Hold(string value)
        {
            keep.Add(value);
            return $"{keep.Count - 1}";
        }

        var marked = Protected().Replace(text, m => Hold(m.Value));
        foreach (var term in doNotTranslate.Where(t => t.Length > 0).OrderByDescending(t => t.Length))
            marked = marked.Replace(term, Hold(term), StringComparison.Ordinal);

        var html = new StringBuilder();
        foreach (var run in InlineText.Parse(marked))
        {
            var escaped = WebUtility.HtmlEncode(run.Text).Replace("\r\n", "\n").Replace("\n", "<br>");
            html.Append(run.Bold ? $"<b>{escaped}</b>" : escaped);
        }
        return Regex.Replace(html.ToString(), "(\\d+)",
            m => int.TryParse(m.Groups[1].Value, out var index) && index >= 0 && index < keep.Count
                ? NoTranslateOpen + WebUtility.HtmlEncode(keep[index]) + "</span>"
                : m.Value);
    }

    public static string FromHtml(string html)
    {
        var text = NoTranslateSpan().Replace(html, m => m.Groups[1].Value);
        text = LineBreak().Replace(text, "\n");
        text = BoldTag().Replace(text, "**");
        text = AnyTag().Replace(text, "");
        text = WebUtility.HtmlDecode(text);
        // Machine translation sometimes pads protected spans or line breaks with spaces.
        text = Regex.Replace(text, @"[ \t]*\n[ \t]*", "\n");
        text = Regex.Replace(text, @" {2,}", " ");
        return text.Trim();
    }
}
