using ManualStudio.Core.Model;

namespace ManualStudio.Assembly;

/// <summary>
/// What a formal release requires. A draft can always be exported; a formal version must be complete: nothing left to
/// confirm (including unchecked AI drafts), no unfilled variables or missing pictures, every screen element explained and
/// every sentence translated. Proofreading warnings and unreviewed translations only need a person's confirmation.
/// </summary>
public static class ReleaseRules
{
    private static readonly HashSet<string> BlockingCodes =
    [
        "content.pending",
        "variable.missing",
        "asset.missing",
        "screen.no-image",
        "screen.element-undescribed",
        "module.empty",
        "manual.no-number",
        "translation.missing",
        "translation.variable",
    ];

    public static bool Blocks(Issue issue) => issue.Severity == IssueSeverity.Error || BlockingCodes.Contains(issue.Code);

    public static bool NeedsConfirmation(Issue issue) =>
        !Blocks(issue) && (issue.Severity == IssueSeverity.Warning || issue.Code == "translation.draft");

    /// <summary>Snapshot notes of formal releases start with this, so earlier releases of a version can be found.</summary>
    public const string FormalNotePrefix = "正式版";

    /// <summary>
    /// A snapshot written while the database transaction commits, but before the files are promoted. It must not be listed
    /// as a formal release: the Word may still fail to be delivered.
    /// </summary>
    public const string PendingFormalNotePrefix = "待交付";
}
