using OpenCCNET;

namespace ManualStudio.Language;

/// <summary>
/// Simplified → Traditional conversion with OpenCC dictionaries.
/// <see cref="ToTaiwan"/> converts characters (Taiwan variants) and then applies <see cref="TaiwanTerms"/>, a short list of
/// equipment-manual wording (屏幕→螢幕, 接口→介面). OpenCC's own "s2twp" phrase table is not used because its IT vocabulary
/// mistranslates machine manuals (设备→裝置, 参数→引數).
/// <see cref="ToTraditional"/> only converts characters, for HMI labels and part lists that must stay as printed.
/// </summary>
public sealed class ChineseConverter
{
    private static readonly Lazy<ChineseConverter> Instance = new(() => new ChineseConverter());

    /// <summary>Mainland term (already in Traditional characters) → Taiwan term. Longer entries are applied first.</summary>
    public static IReadOnlyList<(string From, string To)> TaiwanTerms { get; } = new (string, string)[]
    {
        ("人機接口", "人機介面"),
        ("人機界面", "人機介面"),
        ("觸摸屏", "觸控螢幕"),
        ("屏幕", "螢幕"),
        ("接口", "介面"),
        ("控制程序", "控制程式"),
        ("默認", "預設"),
        ("軟件", "軟體"),
        ("硬件", "硬體"),
        ("鼠標", "滑鼠"),
        ("信號", "訊號"),
        ("設置", "設定"),
        ("視頻", "影片"),
        ("網絡", "網路"),
        ("菜單", "選單"),
        ("打印", "列印"),
        ("傳感器", "感測器"),
        ("電機", "馬達"),
        ("絲杆", "螺桿"),
        ("絲桿", "螺桿"),
        ("帶輪", "皮帶輪"),
        ("觸摸", "觸控"),
    }.OrderByDescending(t => t.Item1.Length).ToList();

    private readonly Lock _gate = new();

    static ChineseConverter()
    {
        // OpenCCDotNet loads its embedded dictionaries once; without this every call fails.
        ZhConverter.Initialize();
    }

    private ChineseConverter()
    {
    }

    public static ChineseConverter Shared => Instance.Value;

    public string ToTaiwan(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        string converted;
        lock (_gate)
            converted = ConvertOutsideQuotes(text, part => ZhConverter.HansToTW(part, false));
        return ConvertOutsideQuotes(converted, ApplyTaiwanTerms);
    }

    public string ToTraditional(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        lock (_gate)
            return ConvertOutsideQuotes(text, part => ZhConverter.HansToHant(part));
    }

    private static string ApplyTaiwanTerms(string text)
    {
        foreach (var (from, to) in TaiwanTerms)
            text = text.Replace(from, to, StringComparison.Ordinal);
        // Protect compound terms where 帶輪 must not gain an extra 皮 prefix (applied inside ConvertOutsideQuotes so quoted HMI text and {變數} stay untouched).
        return text
            .Replace("皮皮帶輪", "皮帶輪", StringComparison.Ordinal)
            .Replace("同步皮帶輪", "同步帶輪", StringComparison.Ordinal)
            .Replace("時規皮帶輪", "時規帶輪", StringComparison.Ordinal)
            .Replace("張緊皮帶輪", "張緊帶輪", StringComparison.Ordinal);
    }

    /// <summary>
    /// Converts only the text outside 「…」/『…』 and {變數} placeholders. Quoted text is what the HMI actually shows,
    /// and placeholders are field keys, so both must stay byte-for-byte as written.
    /// </summary>
    private static string ConvertOutsideQuotes(string text, Func<string, string> convert)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var close = text[i] switch { '「' => '」', '『' => '』', '{' => '}', _ => '\0' };
            if (close == '\0')
                continue;
            var end = FindProtectedSpanEnd(text, i, close);
            if (end < 0)
                continue;
            builder.Append(convert(text[start..i]));
            builder.Append(text[i..(end + 1)]);
            start = end + 1;
            i = end;
        }
        builder.Append(convert(text[start..]));
        return builder.ToString();
    }

    private static int FindProtectedSpanEnd(string text, int openIndex, char close)
    {
        var limit = close == '}' ? Math.Min(text.Length, openIndex + 42) : text.Length;
        for (var j = openIndex + 1; j < limit; j++)
        {
            var c = text[j];
            if (c == close)
                return close == '}' && j == openIndex + 1 ? -1 : j;
            if (c is '\r' or '\n' || (close == '}' && c == '{'))
                return -1;
        }
        return -1;
    }

    /// <summary>
    /// Characters OpenCC converts that are nonetheless correct Traditional characters in common use (干擾, 以後 vs 後, 裡/里程, 台…),
    /// so they never count as Simplified leftovers.
    /// </summary>
    private const string SharedForms = "干后里面台余只系制范松斗谷丑卜冲才几了么千志致准周折伙划咸困朴术胡须御云借布占叶表征注沈游";

    /// <summary>
    /// Simplified characters left in text that should be Traditional: positions changed by a phrase-aware conversion of the
    /// whole text, minus characters that are also valid Traditional forms.
    /// </summary>
    public IReadOnlyList<char> SimplifiedCharacters(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];
        // Quoted device text is intentionally left as printed, so it must not be reported as a simplified leftover.
        var masked = MaskQuoted(text);
        var converted = ToTraditional(masked);
        var found = new List<char>();
        if (converted.Length == masked.Length)
        {
            for (var i = 0; i < masked.Length; i++)
                if (masked[i] != '\0' && masked[i] != converted[i] && !char.IsSurrogate(masked[i])
                    && !SharedForms.Contains(masked[i]) && !found.Contains(masked[i]))
                    found.Add(masked[i]);
            return found;
        }

        // When non-BMP characters change UTF-16 length during OpenCC conversion, fall back per distinct BMP CJK
        // character so ordinary Simplified leftovers are still detected without locking on ASCII/punctuation.
        var checkedChars = new HashSet<char>();
        foreach (var rune in masked.EnumerateRunes())
        {
            if (!rune.IsBmp || rune.Value == 0)
                continue;
            var ch = (char)rune.Value;
            if (!TextMatching.IsCjk(ch) || SharedForms.Contains(ch) || !checkedChars.Add(ch))
                continue;
            var single = ch.ToString();
            if (ToTraditional(single) != single)
                found.Add(ch);
        }
        return found;
    }

    private static string MaskQuoted(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var close = chars[i] switch { '「' => '」', '『' => '』', '{' => '}', _ => '\0' };
            if (close == '\0')
                continue;
            var end = FindProtectedSpanEnd(text, i, close);
            if (end < 0)
                continue;
            for (var j = i; j <= end; j++)
                chars[j] = '\0';
            i = end;
        }
        return new string(chars);
    }
}
