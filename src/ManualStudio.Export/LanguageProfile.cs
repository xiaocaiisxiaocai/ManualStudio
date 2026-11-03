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
    string EnglishUi,
    string TranslatedName,
    string ElementDescription,
    string GlossaryTitle,
    string GlossaryTerm,
    string GlossaryTranslation,
    string GlossaryDefinition,
    string DraftMark,
    IReadOnlyDictionary<NoticeLevel, string> NoticeLabels);

/// <summary>
/// Fonts and language tags per output language. Every profile keeps a Traditional Chinese East Asian font because screen
/// texts stay Chinese in all languages; Thai is a complex script in Word, so it needs the cs font and bidi tag.
/// </summary>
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

    public bool IsSource => Code == ManualLanguages.Source;

    public static LanguageProfile For(string code) => code switch
    {
        ManualLanguages.English => English,
        ManualLanguages.Thai => Thai,
        ManualLanguages.Vietnamese => Vietnamese,
        _ => TraditionalChinese,
    };

    public static LanguageProfile TraditionalChinese { get; } = new(
        ManualLanguages.Source, "Arial", ChineseFont, "Arial", "en-US", "zh-TW", null,
        new ExportText("目錄", "若目錄未顯示，請在 Word 中於目錄上按右鍵選擇「更新功能變數」。",
            "機型", "手冊編號", "版本", "日期", "第 {0} 頁", "編號", "圖", "畫面文字", "英文介面", "譯名", "說明",
            "附錄：術語表", "術語", "譯名", "說明", "草稿・未正式發行",
            new Dictionary<NoticeLevel, string>
            {
                [NoticeLevel.Note] = "說明",
                [NoticeLevel.Caution] = "注意",
                [NoticeLevel.Warning] = "警告",
                [NoticeLevel.Danger] = "危險",
            }));

    public static LanguageProfile English { get; } = new(
        ManualLanguages.English, "Arial", ChineseFont, "Arial", "en-US", "zh-TW", null,
        new ExportText("Contents", "If the table of contents is empty, right-click it in Word and choose \"Update Field\".",
            "Model", "Manual No.", "Version", "Date", "Page {0}", "No.", "Photo", "Screen text", "English UI", "Name", "Description",
            "Appendix: Glossary", "Term (Chinese)", "English", "Explanation", "DRAFT – not released",
            new Dictionary<NoticeLevel, string>
            {
                [NoticeLevel.Note] = "NOTE",
                [NoticeLevel.Caution] = "CAUTION",
                [NoticeLevel.Warning] = "WARNING",
                [NoticeLevel.Danger] = "DANGER",
            }));

    public static LanguageProfile Thai { get; } = new(
        ManualLanguages.Thai, "Leelawadee UI", ChineseFont, "Leelawadee UI", "en-US", "zh-TW", "th-TH",
        new ExportText("สารบัญ", "หากสารบัญว่างเปล่า ให้คลิกขวาที่สารบัญใน Word แล้วเลือก \"อัปเดตเขตข้อมูล\"",
            "รุ่น", "เลขที่คู่มือ", "ฉบับ", "วันที่", "หน้า {0}", "ลำดับ", "รูปภาพ", "ข้อความบนหน้าจอ", "หน้าจอภาษาอังกฤษ", "ชื่อ", "คำอธิบาย",
            "ภาคผนวก: อภิธานศัพท์", "คำศัพท์ (จีน)", "ภาษาไทย", "คำอธิบาย", "ฉบับร่าง – ยังไม่เผยแพร่อย่างเป็นทางการ",
            new Dictionary<NoticeLevel, string>
            {
                [NoticeLevel.Note] = "หมายเหตุ",
                [NoticeLevel.Caution] = "ข้อควรระวัง",
                [NoticeLevel.Warning] = "คำเตือน",
                [NoticeLevel.Danger] = "อันตราย",
            }));

    public static LanguageProfile Vietnamese { get; } = new(
        ManualLanguages.Vietnamese, "Arial", ChineseFont, "Arial", "vi-VN", "zh-TW", null,
        new ExportText("Mục lục", "Nếu mục lục trống, hãy nhấp chuột phải vào mục lục trong Word và chọn \"Update Field\".",
            "Model", "Số tài liệu", "Phiên bản", "Ngày", "Trang {0}", "STT", "Ảnh", "Chữ trên màn hình", "Giao diện tiếng Anh", "Tên gọi", "Mô tả",
            "Phụ lục: Bảng thuật ngữ", "Thuật ngữ (tiếng Trung)", "Tiếng Việt", "Giải thích", "BẢN NHÁP – chưa phát hành chính thức",
            new Dictionary<NoticeLevel, string>
            {
                [NoticeLevel.Note] = "GHI CHÚ",
                [NoticeLevel.Caution] = "CHÚ Ý",
                [NoticeLevel.Warning] = "CẢNH BÁO",
                [NoticeLevel.Danger] = "NGUY HIỂM",
            }));
}
