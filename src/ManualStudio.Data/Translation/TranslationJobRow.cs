namespace ManualStudio.Data.Translation;

/// <summary>
/// One translation job: a single submit over the whole manual, one glossary, one output. A blocked job keeps its reasons
/// but never stores an output document, so a half-finished translation can never be mistaken for a deliverable.
/// </summary>
public sealed class TranslationJobRow
{
    public Guid Id { get; set; }
    public int ManualId { get; set; }
    public string LanguagesJson { get; set; } = "[]";
    public string Status { get; set; } = "";
    public int SegmentCount { get; set; }
    public int MissingCount { get; set; }
    public string? OutputJson { get; set; }
    public string? OutputHash { get; set; }
    public string? SafetyJson { get; set; }
    public string? ReasonsJson { get; set; }
    public string? ErrorCode { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public int RowVersion { get; set; }
}
