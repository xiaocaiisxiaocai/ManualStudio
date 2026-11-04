namespace ManualStudio.Core.Model;

public enum DocumentKind
{
    Spec,
    Timing,
    PlcComments,
    Alarms,

    /// <summary>HMI parts list with device addresses (e.g. a GP-Pro EX cross reference export).</summary>
    HmiParts,
    Other,
}

/// <summary>A reference document attached to a machine (technical spec, timing chart, PLC comments, alarm list), kept as plain text for AI drafting.</summary>
public class MachineDocument
{
    public int Id { get; set; }
    public int MachineId { get; set; }
    public DocumentKind Kind { get; set; }
    public string FileName { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

/// <summary>Manual languages. Content is written in <see cref="Source"/> and translated into <see cref="Targets"/>.</summary>
public static class ManualLanguages
{
    public const string Source = "zh-TW";
    public const string English = "en";
    public const string Thai = "th";
    public const string Vietnamese = "vi";

    public static IReadOnlyList<string> Targets { get; } = [English, Thai, Vietnamese];
    public static IReadOnlyList<string> All { get; } = [Source, English, Thai, Vietnamese];

    public static string NameOf(string code) => code switch
    {
        Source => "台灣繁體",
        English => "English",
        Thai => "ภาษาไทย",
        Vietnamese => "Tiếng Việt",
        _ => code,
    };
}

/// <summary>
/// A term with its fixed translation and explanation in every language (术语库). The machine translation channel cannot
/// enforce them, so a translation that ignores a fixed term is reported by the post-translation check; terms used in a
/// manual are listed in its glossary appendix.
/// </summary>
public class Term
{
    public int Id { get; set; }

    /// <summary>The term in Traditional Chinese, as written in manuals.</summary>
    public string Source { get; set; } = "";

    /// <summary>Other source spellings with the same meaning (原點復歸 / 原點複歸).</summary>
    public List<string> Aliases { get; set; } = [];

    /// <summary>Language code → term in that language.</summary>
    public Dictionary<string, string> Translations { get; set; } = [];

    /// <summary>Language code (including zh-TW) → explanation for readers.</summary>
    public Dictionary<string, string> Definitions { get; set; } = [];

    /// <summary>Kept as-is in every language (JOG, Tray, PLC…), protected from machine translation.</summary>
    public bool DoNotTranslate { get; set; }

    public string? Notes { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public string? UpdatedBy { get; set; }

    public IEnumerable<string> SourceForms => new[] { Source }.Concat(Aliases).Where(s => s.Length > 0);

    /// <summary>The term in a language: itself when it is not translated, otherwise the stored translation (or null).</summary>
    public string? In(string language) =>
        language == ManualLanguages.Source || DoNotTranslate ? Source
        : Translations.TryGetValue(language, out var text) && !string.IsNullOrWhiteSpace(text) ? text
        : null;
}

public enum TranslationStatus
{
    /// <summary>Machine translation or unreviewed edit.</summary>
    Draft,

    /// <summary>Checked by a person who reads the language.</summary>
    Reviewed,
}

/// <summary>
/// Translation memory: one translation of one source text into one language. Keyed by the exact source text, so a changed
/// source automatically needs a new translation, and identical sentences across manuals are translated once.
/// </summary>
public class TranslationEntry
{
    public int Id { get; set; }
    public string SourceHash { get; set; } = "";
    public string Source { get; set; } = "";
    public string Language { get; set; } = "";
    public string Text { get; set; } = "";
    public TranslationStatus Status { get; set; }

    /// <summary>Where the text came from: "Google", "Google（經英文）", "人工", "Excel 審核".</summary>
    public string? Origin { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public string? UpdatedBy { get; set; }

    public static string HashOf(string source) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source)))[..32];
}

/// <summary>A translation looked up while rendering a manual in another language.</summary>
public sealed record TranslationHit(string Text, bool Reviewed, int TermMismatches);

public enum SegmentKind
{
    Title,
    Text,

    /// <summary>Screen text; never replaced in the manual, its translation is shown as the "translated name" column.</summary>
    ScreenLabel,

    /// <summary>Value of a machine or company variable, e.g. 機型名稱.</summary>
    Variable,
}

/// <summary>Source text → translation in the language being rendered.</summary>
public interface ITranslationLookup
{
    string Language { get; }
    TranslationHit? Find(string source, SegmentKind kind);
}

/// <summary>Optionally implemented by lookups that want to know where each text comes from (e.g. to list segments).</summary>
public interface ITranslationContext
{
    void Enter(string location, int? nodeId);
}
