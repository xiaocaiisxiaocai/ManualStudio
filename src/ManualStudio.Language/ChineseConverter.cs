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
        converted = ConvertOutsideQuotes(converted, ApplyTaiwanTerms);
        // "皮帶輪" must not become "皮皮帶輪" when the source already said 皮帶輪.
        return converted.Replace("皮皮帶輪", "皮帶輪", StringComparison.Ordinal);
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
        return text;
    }

    /// <summary>
    /// Converts only the text outside 「…」/『…』. Quoted text is what the HMI actually shows, so it must stay exactly as
    /// printed; converting it would make the manual disagree with the screen.
    /// </summary>
    private static string ConvertOutsideQuotes(string text, Func<string, string> convert)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var close = text[i] switch { '「' => '」', '『' => '』', _ => '\0' };
            if (close == '\0')
                continue;
            var end = text.IndexOf(close, i + 1);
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
        if (converted.Length != masked.Length)
            return [];
        var found = new List<char>();
        for (var i = 0; i < masked.Length; i++)
            if (masked[i] != '\0' && masked[i] != converted[i] && !SharedForms.Contains(masked[i]) && !found.Contains(masked[i]))
                found.Add(masked[i]);
        return found;
    }

    private static string MaskQuoted(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var close = chars[i] switch { '「' => '」', '『' => '』', _ => '\0' };
            if (close == '\0')
                continue;
            var end = Array.IndexOf(chars, close, i + 1);
            if (end < 0)
                continue;
            for (var j = i; j <= end; j++)
                chars[j] = '\0';
            i = end;
        }
        return new string(chars);
    }
}
