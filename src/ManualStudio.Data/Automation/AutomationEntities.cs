namespace ManualStudio.Data.Automation;

// Database rows for the automation workflow. Times are UTC; logical ids are Guid.
// Append-only tables have SQLite triggers created by the migration; repositories never update them.

public sealed class WorkPackageRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Status { get; set; } = "Created";
    public string CurrentStage { get; set; } = "Ingest";
    public Guid? CurrentRunId { get; set; }
    public long RunGeneration { get; set; }
    public int TargetMachineId { get; set; }
    public string TargetSpecJson { get; set; } = "{}";
    public string LanguagesJson { get; set; } = "[]";
    public int? TemplateId { get; set; }
    public Guid OutputRootId { get; set; }
    public string DataPolicyJson { get; set; } = "{}";
    public string SourceSetHash { get; set; } = "";
    public Guid? CurrentDraftRevisionId { get; set; }
    public string? LastErrorCode { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public int RowVersion { get; set; }
}

public sealed class AutomationRunRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkPackageId { get; set; }
    public long Generation { get; set; }
    public string WorkflowDefinitionVersion { get; set; } = "";
    public string PolicyVersion { get; set; } = "";
    public Guid? ProviderProfileId { get; set; }
    public string Status { get; set; } = "Running";
    public long FenceToken { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public DateTime? CancelRequestedAtUtc { get; set; }
    public string BudgetJson { get; set; } = "{}";
    public string UsageJson { get; set; } = "{}";
    public string? CheckpointHeadId { get; set; }
    public string? CheckpointHeadHash { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAtUtc { get; set; }
    public int RowVersion { get; set; }
}

public sealed class StepExecutionRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunId { get; set; }
    public string StepKey { get; set; } = "";
    public string InputHash { get; set; } = "";
    public int AttemptNo { get; set; } = 1;
    public string Status { get; set; } = "Pending";
    public long FenceToken { get; set; }
    public string? OutputBlobHash { get; set; }
    public string? OutputHash { get; set; }
    public string? OutputJson { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
    public int RowVersion { get; set; }
}

public sealed class ToolInvocationRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunId { get; set; }
    public Guid? StepId { get; set; }
    public string ToolName { get; set; } = "";
    public string ToolVersion { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public string ArgumentsHash { get; set; } = "";
    public long ExpectedVersion { get; set; }
    public string Status { get; set; } = "Running";
    public string? ResultBlobHash { get; set; }
    public string? ResultJson { get; set; }
    public Guid? MutationId { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedAtUtc { get; set; }
}

public sealed class WorkflowCheckpointRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunId { get; set; }
    public int Sequence { get; set; }
    public Guid? ParentId { get; set; }
    public string WorkflowVersion { get; set; } = "";
    public string FrameworkVersion { get; set; } = "";
    public string AgentIdentityHash { get; set; } = "";
    public string SchemaVersion { get; set; } = "";
    public string PayloadHash { get; set; } = "";
    public string PayloadBlobHash { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class TaskEventRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkPackageId { get; set; }
    public Guid RunId { get; set; }
    public long Sequence { get; set; }
    public string Type { get; set; } = "";
    public string Message { get; set; } = "";
    public string? PayloadJson { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SourceArtifactRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? WorkPackageId { get; set; }
    public Guid? LibrarySourceId { get; set; }
    public string DisplayName { get; set; } = "";
    public string Kind { get; set; } = "Other";
    public Guid? CurrentRevisionId { get; set; }
    public DateTime? ArchivedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SourceBlobRow
{
    public string Hash { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public long Length { get; set; }
    public string MediaType { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SourceRevisionRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SourceArtifactId { get; set; }
    public int RevisionNo { get; set; }
    public string BlobHash { get; set; } = "";
    public long ByteLength { get; set; }
    public string MediaType { get; set; } = "";
    public string SourceRole { get; set; } = "Other";
    public string ParserVersion { get; set; } = "";
    public string PrivacyClass { get; set; } = "Normal";
    public string DeclaredAuthorityScopeJson { get; set; } = "{}";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class EvidenceItemRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? SourceRevisionId { get; set; }
    public string AnalysisVersion { get; set; } = "";
    public string? LocatorJson { get; set; }
    public string? RawTextHash { get; set; }
    public string? Excerpt { get; set; }
    public Guid? ImageOccurrenceId { get; set; }
    public string? OcrBox { get; set; }
    public string ExtractionMethod { get; set; } = "";
    public string ExtractionVersion { get; set; } = "";
    public string FactKind { get; set; } = "Other";
    public string? ValueJson { get; set; }
    public string? Unit { get; set; }
    public string SemanticRole { get; set; } = "Unknown";
    public string VerificationState { get; set; } = "Unverified";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AutomationDraftRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WorkPackageId { get; set; }
    public Guid? CurrentRevisionId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int RowVersion { get; set; }
}

public sealed class DraftRevisionRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DraftId { get; set; }
    public int RevisionNo { get; set; }
    public int? BaseManualId { get; set; }
    public string? BaseManualHash { get; set; }
    public string InputSnapshotHash { get; set; } = "";
    public string SourceSetHash { get; set; } = "";
    public Guid? KnowledgeReleaseId { get; set; }
    public string? MachineProfileJson { get; set; }
    public string DraftTreeBlobHash { get; set; } = "";
    public string? TranslationSnapshotHash { get; set; }
    public string ChangeSetHash { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public Guid CreatedByRunId { get; set; }
    public string DocumentJson { get; set; } = "{}";
    public string ChangesJson { get; set; } = "[]";
    public string IssuesJson { get; set; } = "[]";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ReviewPackageRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DraftRevisionId { get; set; }
    public string PackageHash { get; set; } = "";
    public string ValidationReportHash { get; set; } = "";
    public string PreparedArtifactManifestBlobHash { get; set; } = "";
    public string PreparedArtifactManifestHash { get; set; } = "";
    public string PublicationPlanBlobHash { get; set; } = "";
    public string PublicationPlanHash { get; set; } = "";
    public string? QaManifestBlobHash { get; set; }
    public string? QaManifestHash { get; set; }
    public string Status { get; set; } = "Preparing";
    public string OperationsJson { get; set; } = "[]";
    public string IssuesJson { get; set; } = "[]";
    public string ArtifactsJson { get; set; } = "[]";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int RowVersion { get; set; }
}

public sealed class ReviewOperationDecisionRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ReviewPackageId { get; set; }
    public string PackageHash { get; set; } = "";
    public string Action { get; set; } = "";
    public string SelectedOperationIdsJson { get; set; } = "[]";
    public string? EditedPayloadHash { get; set; }
    public string ActorIdentity { get; set; } = "";
    public string ActorDisplayName { get; set; } = "";
    public string? Comment { get; set; }
    public Guid? CarriedFromDecisionId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ManualFinalApprovalRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ReviewPackageId { get; set; }
    public string PackageHash { get; set; } = "";
    public Guid DraftRevisionId { get; set; }
    public string ApprovedOperationIdsJson { get; set; } = "[]";
    public string PreparedArtifactManifestHash { get; set; } = "";
    public string PublicationPlanHash { get; set; } = "";
    public string QaManifestHash { get; set; } = "";
    public string ActorIdentity { get; set; } = "";
    public string ActorDisplayName { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ManualApprovalRevocationRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ApprovalId { get; set; }
    public string ActorIdentity { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class HumanVerifiedAssertionRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ReviewOperationDecisionId { get; set; }
    public Guid ReviewPackageId { get; set; }
    public string FactKind { get; set; } = "";
    public string ValueJson { get; set; } = "";
    public string ScopeJson { get; set; } = "";
    public string Justification { get; set; } = "";
    public string SupportingEvidenceIdsJson { get; set; } = "[]";
    public string ActorIdentity { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class PublicationAttemptRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string IdempotencyKey { get; set; } = "";
    public Guid ReviewPackageId { get; set; }
    public Guid ManualFinalApprovalId { get; set; }
    public string ApprovedPackageHash { get; set; } = "";
    public string PreparedArtifactManifestBlobHash { get; set; } = "";
    public string PreparedArtifactManifestHash { get; set; } = "";
    public string PublicationPlanBlobHash { get; set; } = "";
    public string PublicationPlanHash { get; set; } = "";
    public int? ManualId { get; set; }
    public string ReleaseVersion { get; set; } = "";
    public string Status { get; set; } = "Staged";
    public string? ExpectedBaseHash { get; set; }
    public string? LeaseOwner { get; set; }
    public long FenceToken { get; set; }
    public DateTime? DbCommittedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int RowVersion { get; set; }
}

public sealed class PublicationArtifactRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AttemptId { get; set; }
    public string Language { get; set; } = "";
    public string Format { get; set; } = "docx";
    public string StagedRelativePath { get; set; } = "";
    public string ArchiveBlobHash { get; set; } = "";
    public string FinalRelativePath { get; set; } = "";
    public string ApprovedArtifactHash { get; set; } = "";
    public string ExpectedExistingState { get; set; } = "Absent";
    public string? ExpectedExistingHash { get; set; }
    public long Length { get; set; }
    public string State { get; set; } = "Planned";
    public string? LastError { get; set; }
}

public sealed class PublicationSnapshotLinkRow
{
    public Guid AttemptId { get; set; }
    public int ManualSnapshotId { get; set; }
}

public sealed class OutputRootRow
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string AuthorizedPath { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
