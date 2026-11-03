using OpenccNetLib;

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

    private readonly Opencc _taiwan = new("s2tw");
    private readonly Opencc _traditional = new("s2t");
    private readonly Lock _gate = new();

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
            converted = _taiwan.Convert(text, false);
        foreach (var (from, to) in TaiwanTerms)
            converted = converted.Replace(from, to, StringComparison.Ordinal);
        // "皮帶輪" must not become "皮皮帶輪" when the source already said 皮帶輪.
        return converted.Replace("皮皮帶輪", "皮帶輪", StringComparison.Ordinal);
    }

    public string ToTraditional(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        lock (_gate)
            return _traditional.Convert(text, false);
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
        var converted = ToTraditional(text);
        if (converted.Length != text.Length)
            return [];
        var found = new List<char>();
        for (var i = 0; i < text.Length; i++)
            if (text[i] != converted[i] && !SharedForms.Contains(text[i]) && !found.Contains(text[i]))
                found.Add(text[i]);
        return found;
    }
}
