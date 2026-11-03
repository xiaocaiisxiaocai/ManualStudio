namespace ManualStudio.Core.Model;

/// <summary>
/// The fixed explanation of one piece of HMI screen text (释义库). When a screen shows this label, its description is filled in
/// without asking anyone. <see cref="Description"/> may contain <c>{group}</c> or <c>{group|預設}</c>, replaced by the element's group.
/// Scope rules match modules: machine &gt; series &gt; builtin.
/// </summary>
public class LabelEntry
{
    public int Id { get; set; }

    /// <summary>Text as it appears on screen.</summary>
    public string Label { get; set; } = "";

    /// <summary>Other spellings that mean the same element (typos on HMIs, simplified forms, OCR slips).</summary>
    public List<string> Aliases { get; set; } = [];

    public ElementKind Kind { get; set; } = ElementKind.Button;
    public string Description { get; set; } = "";
    public string? LabelEn { get; set; }
    public ModuleScope Scope { get; set; } = ModuleScope.Builtin;
    public int? SeriesId { get; set; }
    public int? MachineId { get; set; }
    public string? Notes { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public string? UpdatedBy { get; set; }

    /// <summary>Earlier descriptions, newest last.</summary>
    public List<LabelHistory> History { get; set; } = [];
}

public sealed record LabelHistory(DateTime At, string? By, string Description);

/// <summary>
/// A sentence template for labels that have no library entry yet, chosen by regular expression on the label,
/// e.g. <c>^(.+?)-?伸$</c> → <c>按此鍵可使{1}伸出。</c>. Placeholders: <c>{1}</c>…<c>{9}</c> capture groups,
/// <c>{label}</c>, and <c>{group}</c>/<c>{group|預設}</c>.
/// </summary>
public class LabelPattern
{
    public int Id { get; set; }
    public string Regex { get; set; } = "";
    public ElementKind Kind { get; set; } = ElementKind.Button;
    public string Template { get; set; } = "";

    /// <summary>Lower runs first.</summary>
    public int Priority { get; set; }

    public string? Notes { get; set; }
}
