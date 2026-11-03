using ManualStudio.Automation.Contracts.Review;

namespace ManualStudio.Automation.Contracts.Publication;

public enum OverwritePolicy
{
    RejectExisting,
    VersionedName,
    ApprovedReplaceWithBackup,
}

public enum ExpectedExistingState
{
    Absent,
    Present,
}

public enum PublicationAttemptStatus
{
    Staged,
    DbCommitted,
    Completed,
    Failed,
    RecoveryRequired,
    Cancelled,
}

public enum PublicationArtifactState
{
    Planned,
    Staged,
    Moved,
    Completed,
    Failed,
    BackedUp,
}

public sealed record PublicationPlanEntry(
    Guid ArtifactId,
    string Language,
    string Format,
    string FinalRelativePath,
    OverwritePolicy OverwritePolicy,
    ExpectedExistingState ExpectedExistingState,
    string? ExpectedExistingHash);

public sealed record PublicationPlanDto(
    Guid OutputRootId,
    OverwritePolicy OverwritePolicy,
    IReadOnlyList<PublicationPlanEntry> Entries);

public sealed record PublicationArtifactDto(
    Guid Id,
    Guid AttemptId,
    string Language,
    string Format,
    string StagedRelativePath,
    string ArchiveBlobHash,
    string FinalRelativePath,
    string ApprovedArtifactHash,
    ExpectedExistingState ExpectedExistingState,
    string? ExpectedExistingHash,
    long Length,
    PublicationArtifactState State,
    string? LastError);

public sealed record PublicationManifestDto(
    Guid AttemptId,
    Guid ReviewPackageId,
    string ApprovedPackageHash,
    string ManualIdentity,
    string ReleaseVersion,
    Guid OutputRootId,
    OverwritePolicy OverwritePolicy,
    IReadOnlyList<PublicationArtifactDto> Artifacts,
    Guid ManualFinalApprovalId,
    string PreparedArtifactManifestHash,
    string PreparedArtifactManifestBlobHash,
    string PublicationPlanHash,
    string PublicationPlanBlobHash)
{
    public int SchemaVersion => 1;
}

public sealed record PublicationAttemptDto(
    Guid Id,
    Guid ReviewPackageId,
    Guid ManualFinalApprovalId,
    string ApprovedPackageHash,
    int? ManualId,
    string ReleaseVersion,
    PublicationAttemptStatus Status,
    long RowVersion,
    DateTime CreatedAtUtc,
    DateTime? DbCommittedAtUtc,
    DateTime? CompletedAtUtc,
    string? LastError,
    IReadOnlyList<PublicationArtifactDto> Artifacts,
    IReadOnlyList<int> ManualSnapshotIds,
    string? RecoveryReference);

public sealed record PublicationStatusDto(
    Guid AttemptId,
    PublicationAttemptStatus Status,
    int CompletedArtifacts,
    int TotalArtifacts,
    bool VisibleAsPublished,
    string? LastError,
    string? RecoveryReference,
    IReadOnlyList<PublicationArtifactDto> Artifacts);

public sealed record ApproveAndPublishResult(ManualFinalApprovalDto Approval, PublicationAttemptDto Attempt);

public sealed record PublishApprovalRefDto(
    Guid ApprovalId,
    Guid ReviewPackageId,
    string PackageHash,
    Guid DraftRevisionId,
    string PreparedArtifactManifestHash,
    string PublicationPlanHash,
    string QaManifestHash,
    DateTime ApprovedAtUtc,
    bool Revoked);
