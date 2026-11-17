using ManualStudio.Core.Model;

namespace ManualStudio.Assembly;

/// <summary>
/// What a formal release requires. A draft can always be exported; a formal version must be complete: nothing left to
/// confirm (including unchecked AI drafts), no unfilled variables or missing pictures and every screen element explained.
/// Proofreading warnings only need a person's confirmation.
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
        "screen.element-unreviewed",
        "module.empty",
        "manual.no-number",
    ];

    public static bool Blocks(Issue issue) => issue.Severity == IssueSeverity.Error || BlockingCodes.Contains(issue.Code);

    public static bool NeedsConfirmation(Issue issue) =>
        !Blocks(issue) && issue.Severity == IssueSeverity.Warning;

    /// <summary>Snapshot notes of formal releases start with this, so earlier releases of a version can be found.</summary>
    public const string FormalNotePrefix = "正式版";
}
