using ManualStudio.Assembly;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Core.Model;

namespace ManualStudio.Data.Publication;

/// <summary>
/// One release contract for every path that produces a formal Word. <see cref="Blockers"/> must be fixed in the content
/// (missing variables, pictures, translations, empty modules, no manual number, undescribed screen elements); a local
/// review decision can never waive them. <see cref="Confirmations"/> (unconfirmed 【待確認】 text) can only pass with an
/// explicit accepted decision recorded by a person, not by rejecting the operation or leaving it pending.
/// </summary>
public sealed record ReleaseGateReport(IReadOnlyList<ValidationIssue> Blockers, IReadOnlyList<ValidationIssue> Confirmations)
{
    public bool BlocksFormalRelease => Blockers.Count > 0;

    public IReadOnlyList<string> BlockerMessages => Blockers.Select(b => b.Message).Distinct(StringComparer.Ordinal).ToList();

    public string Hash => CanonicalJson.Hash(this);

    public string Describe() => BlocksFormalRelease
        ? "正式版不完整：" + string.Join("；", BlockerMessages.Take(5))
        : Confirmations.Count == 0 ? "正式版完整性检查通过。" :
        $"仍有 {Confirmations.Count} 项待确认内容，必须由人工逐项确认后才能正式发布。";
}

public static class ReleaseGate
{
    public const string PendingCode = "content.pending";

    /// <summary>Codes that a person cannot confirm away: the document itself is incomplete.</summary>
    public static readonly IReadOnlySet<string> HardCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "variable.missing",
        "asset.missing",
        "screen.no-image",
        "screen.element-undescribed",
        "module.empty",
        "manual.no-number",
        "translation.missing",
        "translation.variable",
    };

    public static ReleaseGateReport Evaluate(string manualNo, IReadOnlyList<ValidationIssue> draftIssues,
        IReadOnlyList<Issue> renderIssues)
    {
        var blockers = new List<ValidationIssue>();
        var confirmations = new List<ValidationIssue>();

        void Add(ValidationIssue issue)
        {
            var target = issue.Code == PendingCode ? confirmations : blockers;
            // The validator and the renderer describe the same pending node with different wording; the identity is the node,
            // not the message text (comparing text made an accepted confirmation unable to match the other description).
            var duplicate = issue.Code == PendingCode
                ? target.Any(existing => existing.NodeKey == issue.NodeKey)
                : target.Any(existing => existing.Code == issue.Code && existing.Message == issue.Message
                                         && existing.NodeKey == issue.NodeKey);
            if (!duplicate) target.Add(issue);
        }

        foreach (var issue in draftIssues)
        {
            var blocking = issue.Blocking || issue.Severity == "Error";
            if (!blocking) continue;
            Add(issue);
        }
        foreach (var issue in renderIssues)
        {
            if (issue.Severity == IssueSeverity.Error || HardCodes.Contains(issue.Code) || issue.Code == PendingCode)
                Add(new ValidationIssue(issue.Code, issue.Severity.ToString(), issue.Message, issue.NodeKey, Blocking: true));
        }
        if (string.IsNullOrWhiteSpace(manualNo))
            Add(new ValidationIssue("manual.no-number", "Warning", "缺少手册编号，不能正式发布。", Blocking: true));
        return new ReleaseGateReport(blockers, confirmations);
    }

    /// <summary>
    /// A confirmation counts as waived only when a person accepted the operation for the same issue identity: the node key
    /// when the issue belongs to a node, otherwise the manual-level operation title.
    /// </summary>
    public static bool IsConfirmed(ValidationIssue confirmation, IReadOnlyList<ReviewOperationDto> operations)
    {
        foreach (var operation in operations)
        {
            if (operation.Status is not (OperationReviewStatus.Accepted or OperationReviewStatus.AcceptedEdited)) continue;
            if (operation.Kind != ChangeOperationKind.ResolveIssue) continue;
            if (confirmation.NodeKey is Guid key)
            {
                if (operation.NodeKey == key) return true;
                continue;
            }
            if (string.Equals(operation.Title, confirmation.Message, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
