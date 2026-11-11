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
