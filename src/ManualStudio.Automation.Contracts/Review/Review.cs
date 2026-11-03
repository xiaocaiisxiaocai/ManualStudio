using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Sources;

namespace ManualStudio.Automation.Contracts.Review;

public enum ReviewPackageStatus
{
    Preparing,
    Ready,
    Stale,
    Approved,
    Published,
    Failed,
}

public enum ReviewDecisionAction
{
    Accept,
    AcceptEdited,
    Reject,
    Defer,
    RequestRewrite,
}

public sealed record ReviewOperationDto(
    Guid OperationId,
    ChangeOperationKind Kind,
    string Title,
    string? BeforePreview,
    string? AfterPreview,
    IReadOnlyList<Guid> EvidenceIds,
    IReadOnlyList<string> RiskCodes,
    ReviewRequirement ReviewRequirement,
    OperationReviewStatus Status,
    Guid? NodeKey = null,
    string? EvidenceSummary = null,
    bool CanBatchAccept = true)
{
    /// <summary>Human-readable risk list; binding the list itself printed the CLR type name in the review table.</summary>
    public string RiskSummary => RiskCodes.Count == 0 ? "无" : string.Join("、", RiskCodes);
}

public sealed record ReviewPackageDto(
    Guid Id,
    Guid DraftRevisionId,
    string PackageHash,
    string ValidationReportHash,
    string PreparedArtifactManifestHash,
    string PublicationPlanHash,
    string? QaManifestHash,
    ReviewPackageStatus Status,
    long RowVersion,
    IReadOnlyList<ReviewOperationDto> Operations,
    IReadOnlyList<ValidationIssue> Issues,
    IReadOnlyList<ReviewArtifactDto> Artifacts,
    DateTime CreatedAtUtc,
    bool PreviewReady,
    bool VisualQaAvailable);

public sealed record ReviewDecisionItem(
    Guid OperationId,
    ReviewDecisionAction Action,
    string? EditedPayloadJson = null,
    string? Comment = null);

public sealed record ReviewDecisionRequest(
    Guid ReviewPackageId,
    string ExpectedPackageHash,
    IReadOnlyList<ReviewDecisionItem> Decisions,
    string? Comment = null);

public sealed record ReviewOperationDecisionDto(
    Guid Id,
    Guid ReviewPackageId,
    string PackageHash,
    ReviewDecisionAction Action,
    IReadOnlyList<Guid> SelectedOperationIds,
    string? EditedPayloadHash,
    string ActorIdentity,
    string ActorDisplayName,
    string? Comment,
    Guid? CarriedFromDecisionId,
    DateTime CreatedAtUtc);

public sealed record RequestRevisionCommand(
    Guid ReviewPackageId,
    IReadOnlyList<Guid> OperationIds,
    string UserInstruction);

/// <summary>Host-only record of a user's final Word approval. Local decisions cannot create it.</summary>
public sealed record ManualFinalApprovalDto(
    Guid Id,
    Guid ReviewPackageId,
    string PackageHash,
    Guid DraftRevisionId,
    IReadOnlyList<Guid> ApprovedOperationIds,
    string PreparedArtifactManifestHash,
    string PublicationPlanHash,
    string QaManifestHash,
    string ActorIdentity,
    string ActorDisplayName,
    DateTime CreatedAtUtc);

public sealed record ManualApprovalRevocationDto(
    Guid Id,
    Guid ApprovalId,
    string ActorIdentity,
    string Reason,
    DateTime CreatedAtUtc);

/// <summary>Client-supplied subset; the host fills actor identity and verifies all hashes itself.</summary>
public sealed record HostApprovalCommand(
    Guid ReviewPackageId,
    string ExpectedPackageHash,
    Guid ExpectedDraftRevisionId,
    IReadOnlyList<Guid> ApprovedOperationIds,
    string QaManifestHash,
    string PublicationPlanHash,
    string PreparedArtifactManifestHash,
    string? Comment = null);

public sealed record HumanVerifiedFactCommand(
    string FactKind,
    string ValueJson,
    string ScopeJson,
    string Justification,
    IReadOnlyList<Guid> SupportingEvidenceIds);

public sealed record VisualCheckAttestationCommand(
    Guid ReviewPackageId,
    string ExpectedPackageHash,
    IReadOnlyList<string> ArtifactHashes,
    string Method,
    string Note);

public sealed record HumanVerifiedAssertionDto(
    Guid Id,
    Guid? ReviewOperationDecisionId,
    string FactKind,
    string ValueJson,
    string ScopeJson,
    string Justification,
    IReadOnlyList<Guid> SupportingEvidenceIds,
    string ActorIdentity,
    DateTime CreatedAtUtc);

public sealed record ReviewArtifactDto(
    Guid ArtifactId,
    string Language,
    string Format,
    string BlobHash,
    long ByteLength,
    string QaManifestHash,
    string RendererIdentityHash,
    string StagedRelativePath,
    bool VisualQaAvailable,
    string? VisualQaNote,
    string? SnapshotBlobHash = null);

public sealed record PreparedArtifactManifestDto(
    Guid DraftRevisionId,
    string DraftContentHash,
    string ExportOptionsHash,
    IReadOnlyList<ReviewArtifactDto> Artifacts)
{
    public int SchemaVersion => 1;
}

public sealed record ReviewWorkspaceDto(
    ReviewPackageDto Package,
    IReadOnlyList<ReviewArtifactDto> Artifacts,
    ManualFinalApprovalDto? CurrentApproval,
    bool ApprovalRevoked,
    bool CanApprove,
    IReadOnlyList<string> ApprovalBlockers,
    /// <summary>True when a rejected/edited decision still has to be materialised into a new draft and package.</summary>
    bool HasUnappliedDecisions = false);
