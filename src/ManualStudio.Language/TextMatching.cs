using System.Text;
using System.Text.RegularExpressions;

namespace ManualStudio.Language;

/// <summary>Normalization and similarity used to compare labels and passages.</summary>
public static partial class TextMatching
{
    [GeneratedRegex(@"(?<=\p{IsCJKUnifiedIdeographs})\s*[-－–]\s*(?=\p{IsCJKUnifiedIdeographs})")]
    private static partial Regex CjkHyphen();

    /// <summary>
    /// Comparison key: full-width forms folded (ＪＯＧ＋ → jog+), whitespace and hyphens between Chinese characters removed,
    /// 臺 folded to 台. Keeps + and − so JOG+ and JOG- stay different.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        var folded = CjkHyphen().Replace(text.Normalize(NormalizationForm.FormKC), "");
        var builder = new StringBuilder(folded.Length);
        foreach (var c in folded)
        {
            if (char.IsWhiteSpace(c))
                continue;
            builder.Append(c switch
            {
                '臺' => '台',
                _ => char.ToLowerInvariant(c),
            });
        }
        return builder.ToString();
    }

    public static bool IsCjk(char c) => c is >= '一' and <= '鿿' or >= '㐀' and <= '䶿';

    /// <summary>Levenshtein similarity in [0, 1].</summary>
    public static double EditSimilarity(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0)
            return 1;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return 1 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }

    /// <summary>
    /// Whether two normalized labels are probably the same text misread by OCR: mostly equal Chinese,
    /// identical non-Chinese parts (so JOG+ never matches JOG-, nor 完ray matches 完tray).
    /// </summary>
    public static bool IsLikelySameLabel(string a, string b, double threshold = 0.75)
    {
        if (a == b)
            return true;
        if (a.Count(IsCjk) < 3 || b.Count(IsCjk) < 3)
            return false;
        if (!string.Equals(new string(a.Where(c => !IsCjk(c)).ToArray()), new string(b.Where(c => !IsCjk(c)).ToArray()), StringComparison.Ordinal))
            return false;
        return EditSimilarity(a, b) >= threshold;
    }

    /// <summary>Dice coefficient over character bigrams; good for comparing passages of Chinese text.</summary>
    public static double BigramSimilarity(string a, string b)
    {
        var x = Bigrams(Normalize(a));
        var y = Bigrams(Normalize(b));
        if (x.Count == 0 || y.Count == 0)
            return x.Count == y.Count ? 1 : 0;
        var common = 0;
        foreach (var (gram, count) in x)
            if (y.TryGetValue(gram, out var other))
                common += Math.Min(count, other);
        return 2.0 * common / (x.Values.Sum() + y.Values.Sum());
    }

    private static Dictionary<string, int> Bigrams(string text)
    {
        var grams = new Dictionary<string, int>();
        for (var i = 0; i + 1 < text.Length; i++)
        {
            var gram = text.Substring(i, 2);
            grams[gram] = grams.GetValueOrDefault(gram) + 1;
        }
        return grams;
    }
}
