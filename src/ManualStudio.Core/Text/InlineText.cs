using System.Text;
using System.Text.RegularExpressions;

namespace ManualStudio.Core.Text;

public readonly record struct InlineRun(string Text, bool Bold);

/// <summary>
/// The small inline syntax used inside block text: <c>{變數}</c> placeholders and <c>**bold**</c> spans.
/// </summary>
public static partial class InlineText
{
    /// <summary>Marks content that a person must confirm before a formal release.</summary>
    public const string PendingMarker = "【待確認】";

    private const string MissingPrefix = "【待填：";

    [GeneratedRegex(@"\{([^{}\r\n]{1,40})\}")]
    private static partial Regex VariableRegex();

    public static IEnumerable<string> FindVariables(string text) =>
        VariableRegex().Matches(text).Select(m => m.Groups[1].Value.Trim()).Distinct();

    /// <summary>
    /// Substitutes placeholders. Unknown ones become a visible <c>【待填：名稱】</c> marker and are added to <paramref name="missing"/>.
    /// </summary>
    public static string Resolve(string text, Func<string, string?> lookup, ICollection<string>? missing = null)
    {
        if (!text.Contains('{'))
            return text;

        return VariableRegex().Replace(text, match =>
        {
            var key = match.Groups[1].Value.Trim();
            var value = lookup(key);
            if (value is not null)
                return value;
            if (missing is not null && !missing.Contains(key))
                missing.Add(key);
            return MissingPrefix + key + "】";
        });
    }

    public static bool HasMissingMarker(string text) => text.Contains(MissingPrefix, StringComparison.Ordinal);

    /// <summary>Whether the text has Chinese outside placeholders and markers; codes, numbers and bare variables are not translated.</summary>
    public static bool NeedsTranslation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var stripped = VariableRegex().Replace(text, "").Replace(PendingMarker, "", StringComparison.Ordinal);
        return stripped.Any(c => c is >= '一' and <= '鿿' or >= '㐀' and <= '䶿');
    }

    public static bool HasPendingMarker(string text) => text.Contains(PendingMarker, StringComparison.Ordinal);

    /// <summary>
    /// Start of an AI screen draft for a label that is probably not an element (group frame, page title, OCR garble):
    /// the row is meant to be deleted, not confirmed.
    /// </summary>
    public const string NotElementDraft = PendingMarker + "可能不是按鈕：";

    [GeneratedRegex(@"【待確認[^】]*】")]
    private static partial Regex PendingRegex();

    /// <summary>The text once a person has checked it: every 【待確認】, and any 【待確認：…】 note a model added, removed.</summary>
    public static string RemovePendingMarkers(string text) => PendingRegex().Replace(text, "").Trim();

    /// <summary>Splits text into plain and bold runs. An unmatched <c>**</c> is kept as literal text.</summary>
    public static IReadOnlyList<InlineRun> Parse(string text)
    {
        var runs = new List<InlineRun>();
        var position = 0;
        while (position < text.Length)
        {
            var open = text.IndexOf("**", position, StringComparison.Ordinal);
            var close = open < 0 ? -1 : text.IndexOf("**", open + 2, StringComparison.Ordinal);
            if (open < 0 || close < 0)
            {
                runs.Add(new InlineRun(text[position..], false));
                break;
            }
            if (open > position)
                runs.Add(new InlineRun(text[position..open], false));
            if (close > open + 2)
                runs.Add(new InlineRun(text[(open + 2)..close], true));
            position = close + 2;
        }
        return runs;
    }

    public static string StripMarkup(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var run in Parse(text))
            builder.Append(run.Text);
        return builder.ToString();
    }
}
