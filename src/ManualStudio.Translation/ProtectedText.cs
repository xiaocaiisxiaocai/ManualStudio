using System.Text.RegularExpressions;

namespace ManualStudio.Translation;

/// <summary>
/// The one implementation of the "protect, then restore" trick every translation path uses: placeholders, 【待確認】 and
/// do-not-translate terms become ASCII tokens the engine leaves alone, and the restore step verifies that every token
/// survived exactly once. The HTML path wraps protected text in <c>&lt;span translate="no"&gt;</c> for the batch engine and
/// then converts those spans to the same tokens for the web channel; the Word path tokenizes directly.
/// </summary>
public static partial class ProtectedText
{
    /// <summary><c>{變數}</c> and the pending-confirmation marker, in one place.</summary>
    [GeneratedRegex(@"\{[^{}\r\n]{1,40}\}|【待確認】")]
    public static partial Regex Placeholder();

    /// <summary>
    /// A protected span as the batch path sends it. Case-insensitive and attribute-order tolerant on purpose: Google
    /// re-cases the attribute in some languages (<c>&lt;span Translate="no"&gt;</c>, seen with Thai), and a strict pattern
    /// would miss those spans and strip them as generic tags.
    /// </summary>
    [GeneratedRegex("""<span\b[^>]*\btranslate\s*=\s*["']?no["']?[^>]*>(.*?)</span>""",
        RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    public static partial Regex NoTranslateSpan();

    /// <summary>
    /// Tolerates the case and spacing changes a machine translator sometimes introduces ("zqx 0 xqz").
    /// </summary>
    [GeneratedRegex(@"ZQX\s*(\d+)\s*XQZ", RegexOptions.IgnoreCase)]
    public static partial Regex Token();

    public static string TokenFor(int index) => $"ZQX{index}XQZ";

    /// <summary>Replaces every match with a token; returns the text sent to the engine and the values by token index.</summary>
    public static (string Text, List<string> Keep) Tokenize(string text, Regex pattern)
    {
        var keep = new List<string>();
        var result = pattern.Replace(text, match =>
        {
            keep.Add(match.Value);
            return TokenFor(keep.Count - 1);
        });
        GuardNoLiteralToken(text, keep.Count);
        return (result, keep);
    }

    /// <summary>
    /// Replaces every <c>&lt;span translate="no"&gt;…&lt;/span&gt;</c> with a token. Nested or escaped spans can be revealed
    /// by an earlier pass, so a few passes are needed; the count is bounded because every pass strictly removes one pair.
    /// </summary>
    public static (string Text, List<string> Keep) TokenizeSpans(string html, int maxPasses = 3)
    {
        var keep = new List<string>();
        var current = html;
        for (var pass = 0; pass < maxPasses; pass++)
        {
            if (!NoTranslateSpan().IsMatch(current))
                break;
            current = NoTranslateSpan().Replace(current, match =>
            {
                keep.Add(match.Groups[1].Value);
                return TokenFor(keep.Count - 1);
            });
        }
        GuardNoLiteralToken(html, keep.Count);
        return (current, keep);
    }

    /// <summary>
    /// A source that already contains a string shaped like a token cannot be told apart from a real one by the engine or
    /// by the restore step. Failing with an explanation is better than a confusing "token appeared twice" error later.
    /// </summary>
    private static void GuardNoLiteralToken(string text, int protectedCount)
    {
        if (protectedCount > 0 && Token().IsMatch(text))
            throw new InvalidOperationException(
                "原文本身含有形如 ZQX0XQZ 的保护标记字样，机器翻译无法区分它和真正的保护标记；请改写这段文字后再翻译。");
    }

    /// <summary>
    /// Puts the protected values back where their tokens ended up. <paramref name="source"/> names the engine in the error
    /// message; <paramref name="failureSuffix"/> lets a caller add its own consequence (for example "未写入文件。").
    /// </summary>
    public static string Restore(string translated, List<string> keep, string source, string failureSuffix = "")
    {
        if (keep.Count == 0)
            return translated;
        var counts = new int[keep.Count];
        foreach (Match match in Token().Matches(translated))
        {
            // TryParse: a translator can invent a number too large for int, and that must read as "unknown token",
            // not as an OverflowException the UI does not expect.
            if (!int.TryParse(match.Groups[1].Value, out var index) || index < 0 || index >= keep.Count)
                throw new InvalidOperationException($"{source}返回了未知的保护标记 {match.Value}。{failureSuffix}");
            counts[index]++;
        }
        var invalidIndex = Array.FindIndex(counts, count => count != 1);
        if (invalidIndex >= 0)
            throw new InvalidOperationException(
                $"{source}未完整保留变量或不翻译术语（保护标记 {TokenFor(invalidIndex)} 出现 {counts[invalidIndex]} 次）。"
                + failureSuffix);
        return Token().Replace(translated, match =>
        {
            if (!int.TryParse(match.Groups[1].Value, out var index) || index < 0 || index >= keep.Count)
                return match.Value;
            return keep[index];
        });
    }
}
