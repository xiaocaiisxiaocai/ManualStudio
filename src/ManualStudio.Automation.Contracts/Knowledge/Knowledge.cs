using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Model;

namespace ManualStudio.Automation.Contracts.Knowledge;

public enum KnowledgeEntryKind
{
    Label,
    Pattern,
}

public enum KnowledgeOrigin
{
    LegacyImport,
    SeedImport,
    HumanEdit,
    AiCandidate,
    Migration,
    LibraryPack,
    CandidateReview,
    UserReview,
    ManualEdit,
}

public enum KnowledgeVerificationState
{
    UnreviewedLegacy,
    Candidate,
    Approved,
    Rejected,
    Archived,
}

public enum KnowledgeReleaseStatus
{
    Prepared,
    Approved,
    Published,
    LegacyImported,
    Superseded,
    Revoked,
}

public enum KnowledgeDecisionAction
{
    LinkExisting,
    ApproveVariant,
    ApproveTemplate,
    AddAlias,
    SplitVariants,
    MergeEquivalent,
    Reject,
    Defer,
    Deprecate,
}

public enum CandidateStatus
{
    Parsed,
    Classified,
    ReviewReady,
    Accepted,
    Rejected,
    Deferred,
    Superseded,
    DeprecatedSuggested,
}

public enum ApplicabilityMatch
{
    Yes,
    No,
    Unknown,
}

public enum LabelResolutionStatus
{
    Unique,
    Ambiguous,
    NoMatch,
    Conflict,
    Unavailable,
}

public enum LabelMatchKind
{
    Exact,
    ApprovedAlias,
    ApprovedPattern,
    OcrApproximate,
    Semantic,
    AiDraft,
}

/// <summary>Canonical non-null scope owner key; mirrors the database CHECK constraint.</summary>
public static class KnowledgeScopeKey
{
    public const string Builtin = "builtin";

    public static string Series(int id) => $"series:{id}";
    public static string Machine(int id) => $"machine:{id}";

    public static bool IsValid(string? value)
    {
        if (value == Builtin) return true;
        if (value is null) return false;
        if (value.StartsWith("series:", StringComparison.Ordinal))
            return int.TryParse(value.AsSpan(7), out var s) && s > 0;
        if (value.StartsWith("machine:", StringComparison.Ordinal))
            return int.TryParse(value.AsSpan(8), out var m) && m > 0;
        return false;
    }
}

public sealed record KnowledgeEntryRevisionDto(
    Guid Id,
    Guid EntryId,
    int RevisionNo,
    KnowledgeEntryKind Kind,
    string RawLabel,
    string LabelKey,
    IReadOnlyList<string> Aliases,
    string Description,
    ElementKind ElementKind,
    string Language,
    string ScopeOwnerKey,
    string? ContextRuleJson,
    string? ParametersJson,
    KnowledgeOrigin Origin,
    KnowledgeVerificationState Verification,
    string ContentHash,
    DateTime CreatedAtUtc,
    int? LegacyLabelEntryId = null,
    int? LegacyPatternId = null);

public sealed record KnowledgeEntryDto(
    Guid Id,
    KnowledgeEntryKind Kind,
    Guid? CurrentRevisionId,
    DateTime? ArchivedAtUtc,
    int? LegacyLabelEntryId = null,
    int? LegacyPatternId = null);

public sealed record KnowledgeReleaseDto(
    Guid Id,
    int Version,
    Guid? ParentReleaseId,
    string ManifestHash,
    KnowledgeReleaseStatus Status,
    Guid? ApprovalId,
    string? PublishedBy,
    DateTime? PublishedAtUtc,
    long RowVersion);

public sealed record KnowledgeReleaseEntryDto(Guid EntryId, Guid EntryRevisionId);

public sealed record LabelQuery(
    string RawLabel,
    Guid? ElementInstanceId,
    Guid? ScreenInstanceId,
    string? MachineLineageSnapshot,
    string? ScreenTitle,
    string? ModuleKey,
    string? Group,
    IReadOnlyList<string> MechanismTags,
    IReadOnlyList<string> Features,
    ElementKind? ExpectedKind,
    Guid KnowledgeReleaseId,
    string Language = "zh-TW");

public sealed record BoundParameter(string Name, string Value);

public sealed record LabelCandidate(
    Guid EntryRevisionId,
    string Description,
    LabelMatchKind MatchKind,
    ApplicabilityMatch Applicability,
    IReadOnlyList<string> RiskCodes,
    IReadOnlyList<BoundParameter>? BoundParameters = null,
    string? ScopeOwnerKey = null,
    Guid? PatternRevisionId = null);

public sealed record LabelResolution(
    LabelResolutionStatus Status,
    Guid? EntryRevisionId = null,
    Guid? PatternRevisionId = null,
    LabelMatchKind? MatchKind = null,
    string? Description = null,
    IReadOnlyList<BoundParameter>? BoundParameters = null,
    IReadOnlyList<LabelCandidate>? Candidates = null,
    IReadOnlyList<string>? MissingContext = null,
    IReadOnlyList<string>? RiskCodes = null,
    IReadOnlyList<Guid>? EvidenceIds = null,
    string? UnavailableReason = null,
    IReadOnlyList<string>? CheckedScopes = null,
    Guid? KnowledgeReleaseId = null,
    bool CanAutoApply = false)
{
    public static LabelResolution NoMatch(IReadOnlyList<string> checkedScopes, Guid releaseId) =>
        new(LabelResolutionStatus.NoMatch, CheckedScopes: checkedScopes, KnowledgeReleaseId: releaseId);

    public static LabelResolution Unavailable(string reason, LabelResolution? degraded = null) =>
        new(LabelResolutionStatus.Unavailable, UnavailableReason: reason,
            Candidates: degraded?.Candidates, Description: degraded?.Description,
            EntryRevisionId: degraded?.EntryRevisionId, MatchKind: degraded?.MatchKind,
            CheckedScopes: degraded?.CheckedScopes, KnowledgeReleaseId: degraded?.KnowledgeReleaseId);
}

public sealed record KnowledgeCandidateDto(
    Guid CandidateId,
    Guid GroupId,
    string RawLabel,
    string LabelKey,
    string Description,
    string? GroupHeading,
    string? ContextJson,
    IReadOnlyList<Guid> EvidenceIds,
    string SourceLocatorJson,
    CandidateStatus Status,
    KnowledgeOrigin Origin,
    int CandidateVersion,
    IReadOnlyList<SourceLocator>? Locators = null,
    string? Classification = null,
    ElementKind ElementKind = ElementKind.Button,
    IReadOnlyList<string>? RiskCodes = null,
    string? SuggestedTemplateJson = null,
    IReadOnlyList<string>? EvidenceExcerpts = null);

public sealed record KnowledgeConflictGroupDto(
    Guid GroupId,
    string LabelKey,
    string Classification,
    IReadOnlyList<KnowledgeCandidateDto> Candidates,
    IReadOnlyList<string> RiskCodes,
    string? SuggestedTemplate,
    int GroupVersion,
    bool HasBlockingConflict,
    string? GroupKind = null);

public sealed record KnowledgeDecisionRequest(
    Guid GroupId,
    int ExpectedVersion,
    KnowledgeDecisionAction Action,
    string? ApprovedValue,
    string? ScopeJson,
    string? Reason,
    IReadOnlyList<Guid>? CandidateIds = null,
    string? ParametersJson = null);

public sealed record KnowledgeCandidateDecisionDto(
    Guid Id,
    Guid CandidateGroupId,
    int ExpectedCandidateVersion,
    KnowledgeDecisionAction Action,
    string? ApprovedPayloadHash,
    string? EvidenceManifestHash,
    string ActorIdentity,
    KnowledgeOrigin Origin,
    DateTime CreatedAtUtc);

public sealed record KnowledgeReleasePreviewDto(
    Guid Id,
    Guid? ExpectedActiveReleaseId,
    string CandidateDecisionManifestBlobHash,
    string CandidateDecisionManifestHash,
    string ProposedReleaseManifestBlobHash,
    string ProposedReleaseManifestHash,
    string PreviewHash,
    string Status);

public sealed record KnowledgeReleaseApprovalDto(
    Guid Id,
    Guid PreviewId,
    string PreviewHash,
    string DecisionManifestHash,
    Guid? ExpectedActiveReleaseId,
    string ActorIdentity,
    KnowledgeOrigin Origin,
    DateTime CreatedAtUtc);

public sealed record KnowledgeImportOptions(
    bool ClassifyWithAi,
    bool ImportImages,
    bool MarkSoftwareScreensRestricted,
    string? ParserVersion);

public sealed record KnowledgeImportRun(
    Guid Id,
    Guid SourceRevisionId,
    CandidateStatus Status,
    int CandidateCount,
    int GroupCount,
    bool ReusedExisting,
    IReadOnlyList<string> Warnings);

public sealed record ReviewGroupPage(IReadOnlyList<KnowledgeConflictGroupDto> Groups, string? NextCursor, int Total);

/// <summary>A persisted candidate decision with the label it belongs to, so a later session can publish it again.</summary>
public sealed record KnowledgeDecisionRecordDto(
    Guid DecisionId,
    Guid GroupId,
    Guid? CandidateId,
    string LabelKey,
    string? RawLabel,
    string? Description,
    KnowledgeDecisionAction Action,
    string? ApprovedValue,
    string? ScopeJson,
    CandidateStatus CandidateStatus,
    string ActorDisplayName,
    DateTime CreatedAtUtc)
{
    public bool Publishable => Action is KnowledgeDecisionAction.ApproveVariant or KnowledgeDecisionAction.ApproveTemplate
        or KnowledgeDecisionAction.LinkExisting or KnowledgeDecisionAction.AddAlias;
}

public sealed record KnowledgeDecisionPage(IReadOnlyList<KnowledgeDecisionRecordDto> Decisions, string? NextCursor,
    int Total);
