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

/// <summary>Manuals are written and exported in Traditional Chinese only; translation was removed on 2026-11-10.</summary>
public static class ManualLanguages
{
    public const string Source = "zh-TW";
}

/// <summary>Languages the term base still stores names and explanations for (data kept from the translation era).</summary>
public static class TermLanguages
{
    public const string English = "en";
    public const string Thai = "th";
    public const string Vietnamese = "vi";

    public static IReadOnlyList<string> Targets { get; } = [English, Thai, Vietnamese];

    public static string NameOf(string code) => code switch
    {
        ManualLanguages.Source => "台灣繁體",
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

