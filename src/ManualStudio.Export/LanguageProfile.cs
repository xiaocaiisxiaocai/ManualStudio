using ManualStudio.Core.Model;

namespace ManualStudio.Export;

/// <summary>Fixed wording the exporter itself writes (not manual content).</summary>
public sealed record ExportText(
    string Contents,
    string TocHint,
    string Model,
    string ManualNo,
    string Version,
    string Date,
    string PageFormat,
    string ElementNo,
    string ElementImage,
    string ElementLabel,
    string ElementDescription,
    string GlossaryTitle,
    string GlossaryTerm,
    string GlossaryDefinition,
    string DraftMark,
    IReadOnlyDictionary<NoticeLevel, string> NoticeLabels);

/// <summary>Fonts, language tags and fixed wording of the exported Word. Manuals are exported in Traditional Chinese only.</summary>
public sealed record LanguageProfile(
    string Code,
    string LatinFont,
    string EastAsiaFont,
    string ComplexFont,
    string LatinLang,
    string? EastAsiaLang,
    string? ComplexLang,
    ExportText Text)
{
    private const string ChineseFont = "Microsoft JhengHei";

    public static LanguageProfile TraditionalChinese { get; } = new(
        ManualLanguages.Source, "Arial", ChineseFont, "Arial", "en-US", "zh-TW", null,
        new ExportText("目錄", "若目錄未顯示，請在 Word 中於目錄上按右鍵選擇「更新功能變數」。",
            "機型", "手冊編號", "版本", "日期", "第 {0} 頁", "編號", "圖", "畫面文字", "說明",
            "附錄：術語表", "術語", "說明", "草稿・未正式發行",
            new Dictionary<NoticeLevel, string>
            {
                [NoticeLevel.Note] = "說明",
                [NoticeLevel.Caution] = "注意",
                [NoticeLevel.Warning] = "警告",
                [NoticeLevel.Danger] = "危險",
            }));
}
