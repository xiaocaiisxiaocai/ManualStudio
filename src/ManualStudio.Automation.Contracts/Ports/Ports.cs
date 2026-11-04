using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Providers;
using ManualStudio.Automation.Contracts.Publication;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Automation.Contracts.Sources;

namespace ManualStudio.Automation.Contracts.Ports;

public sealed record PagedTaskEvents(IReadOnlyList<TaskEvent> Events, long NextSequence);

public sealed record InputSnapshot(string Hash, string Json);

public sealed record ExportPlan(IReadOnlyList<string> Languages, Guid OutputRootId, string ReleaseVersion, OverwritePolicy OverwritePolicy);

public sealed record RunStepOutput(
    string InputHash,
    string? OutputJson,
    string? OutputHash,
    string? BlobHash,
    StepStatus Status,
    string? ErrorCode,
    string? ErrorMessage,
    bool ModelUsageUnknown);

/// <summary>Application commands from the task page. All writes require host actor and expected version.</summary>
public interface IWorkPackageService
{
    Task<CommandResult<WorkPackageSummary>> CreateTaskAsync(CreateTaskCommand command, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<SourceRevisionSummary>> AddSourceAsync(AddSourceCommand command, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<RunHandle>> StartAsync(Guid workPackageId, long expectedRowVersion, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<RunHandle>> ResumeAsync(Guid workPackageId, string expectedInputSnapshotHash, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<TaskStatusDto>> PauseAsync(Guid workPackageId, long expectedFenceToken, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<TaskStatusDto>> CancelAsync(Guid workPackageId, string reason, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<TaskStatusDto>> GetStatusAsync(Guid workPackageId, CancellationToken ct = default);
    Task<CommandResult<PagedTaskEvents>> GetEventsAsync(Guid workPackageId, long afterSequence, CancellationToken ct = default);
    Task<IReadOnlyList<OutputRoot>> GetOutputRootsAsync(CancellationToken ct = default);
}

public interface ISourceStore
{
    Task<CommandResult<SourceRevisionSummary>> StoreAsync(Guid workPackageId, string displayName, SourceRole role,
        string mediaType, Stream content, SourcePrivacyClass privacy, string declaredAuthorityScopeJson,
        ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<SourceRevisionSummary>> GetRevisionAsync(Guid revisionId, CancellationToken ct = default);
    Task<CommandResult<string>> ReadBlobTextAsync(Guid revisionId, CancellationToken ct = default);
}

public sealed record ParserOptions(string ParserVersion, bool ExtractTables, bool ExtractImages, bool OcrImages);

public interface ISourceParser
{
    bool CanParse(string mediaType, string fileName);
    Task<CommandResult<ParsedArtifact>> ParseAsync(SourceRevisionSummary revision, ParserOptions options, CancellationToken ct = default);
}

public interface IEvidenceStore
{
    Task<CommandResult<string>> AppendAnalysisAsync(Guid sourceRevisionId, string analysisVersion,
        IReadOnlyList<EvidenceItem> items, CancellationToken ct = default);
}

public interface IEvidenceRetriever
{
    Task<CommandResult<EvidencePacket>> QueryAsync(EvidenceQuery query, RunScope scope, CancellationToken ct = default);
}

public interface IKnowledgeCatalog
{
    Task<CommandResult<LabelResolution>> ResolveAsync(LabelQuery query, CancellationToken ct = default);
    Task<CommandResult<KnowledgeReleaseDto>> GetActiveReleaseAsync(CancellationToken ct = default);
    Task<CommandResult<KnowledgeReleaseDto>> GetReleaseAsync(Guid releaseId, CancellationToken ct = default);
    Task<CommandResult<IReadOnlyList<KnowledgeEntryRevisionDto>>> GetRevisionsAsync(Guid releaseId, CancellationToken ct = default);
}

public interface IKnowledgeReviewService
{
    Task<CommandResult<KnowledgeImportRun>> ImportAsync(Guid sourceRevisionId, KnowledgeImportOptions options,
        string expectedSourceHash, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<ReviewGroupPage>> GetGroupsAsync(string? filterJson, string? cursor, int pageSize, CancellationToken ct = default);
    Task<CommandResult<IReadOnlyList<KnowledgeCandidateDecisionDto>>> SubmitDecisionsAsync(
        IReadOnlyList<KnowledgeDecisionRequest> decisions, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<KnowledgeDecisionPage>> GetDecisionsAsync(string? filterJson, string? cursor, int pageSize,
        CancellationToken ct = default);
    Task<CommandResult<KnowledgeReleasePreviewDto>> PrepareReleaseAsync(IReadOnlyList<Guid> decisionIds,
        Guid? expectedActiveReleaseId, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<KnowledgeReleaseApprovalDto>> ApproveReleaseAsync(Guid previewId, string previewHash,
        string decisionManifestHash, Guid? expectedActiveReleaseId, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<KnowledgeReleaseDto>> PublishReleaseAsync(Guid approvalId, Guid? expectedActiveReleaseId,
        ActorContext actor, CancellationToken ct = default);
}

public interface IDraftStore
{
    Task<CommandResult<DraftRevisionDto>> LoadAsync(Guid draftRevisionId, CancellationToken ct = default);
    Task<CommandResult<DraftRevisionDto>> LoadLatestAsync(Guid workPackageId, CancellationToken ct = default);
}

public interface IDraftService
{
    Task<CommandResult<DraftRevisionRef>> AppendProposalAsync(RunScope scope, ProposalEnvelope proposal, CancellationToken ct = default);
    Task<CommandResult<DraftRevisionRef>> ApplyUserEditsAsync(Guid draftRevisionId, string expectedHash,
        IReadOnlyList<ChangeOperationDto> edits, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<DraftRevisionRef>> MarkStaleAsync(Guid draftRevisionId, string reason, CancellationToken ct = default);
}

public interface IDraftValidator
{
    Task<CommandResult<ValidationReport>> ValidateAsync(Guid draftRevisionId, string policyVersion, CancellationToken ct = default);
}

public interface IDraftRenderer
{
    Task<CommandResult<IReadOnlyList<RenderedDocumentSet>>> RenderAsync(Guid draftRevisionId, ExportPlan plan, CancellationToken ct = default);
}

public interface IDraftChangeApplier
{
    Task<CommandResult<Guid>> ApplyAsync(Guid draftRevisionId, string expectedContentHash, RunScope scope, CancellationToken ct = default);
}

public interface IReviewService
{
    Task<CommandResult<ReviewPackageDto>> PrepareReviewAsync(Guid draftRevisionId, string expectedHash, ExportPlan plan, CancellationToken ct = default);
    Task<CommandResult<ReviewWorkspaceDto>> GetReviewPackageAsync(Guid reviewPackageId, CancellationToken ct = default);
    Task<CommandResult<IReadOnlyList<ReviewOperationDecisionDto>>> ReviewOperationsAsync(ReviewDecisionRequest request, ActorContext actor, CancellationToken ct = default);
    /// <summary>Applies accepted/rejected/edited decisions to a new draft revision and prepares a new review package.</summary>
    Task<CommandResult<ReviewPackageDto>> ApplyDecisionsAsync(Guid reviewPackageId, string expectedPackageHash,
        ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<RunHandle>> RequestRevisionAsync(RequestRevisionCommand request, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<HumanVerifiedAssertionDto>> RecordVerifiedFactAsync(Guid reviewPackageId,
        HumanVerifiedFactCommand fact, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<ApproveAndPublishResult>> ApproveAndPublishAsync(HostApprovalCommand command, ActorContext actor, CancellationToken ct = default);
    Task<CommandResult<PublicationStatusDto>> GetPublicationStatusAsync(Guid attemptId, CancellationToken ct = default);
    /// <summary>The newest publication attempt of a review package, so the page can offer recovery after a restart.</summary>
    Task<CommandResult<PublicationAttemptDto>> GetLatestPublicationAttemptAsync(Guid reviewPackageId, CancellationToken ct = default);
    Task<CommandResult<PublicationStatusDto>> ReconcilePublicationAsync(Guid attemptId, long expectedVersion, CancellationToken ct = default);
}

public interface IRunRepository
{
    Task<CommandResult<RunLease>> TryAcquireLeaseAsync(Guid runId, string workerId, long expectedVersion,
        TimeSpan leaseDuration, CancellationToken ct = default);
    Task<CommandResult<RunLease>> RenewLeaseAsync(RunScope scope, TimeSpan leaseDuration, CancellationToken ct = default);
    Task<CommandResult> ReleaseLeaseAsync(RunScope scope, CancellationToken ct = default);
    Task<CommandResult> TryCommitStepAsync(RunScope scope, string stepKey, RunStepOutput output, string expectedInputHash, CancellationToken ct = default);
    Task<CommandResult> TryCommitCheckpointHeadAsync(RunScope scope, CheckpointRef checkpoint, string expectedPreviousHash, CancellationToken ct = default);
    Task<CommandResult<IReadOnlyList<StepStatusDto>>> GetStepsAsync(Guid runId, CancellationToken ct = default);
}

public interface IWorkflowEngineAdapter
{
    Task<CommandResult<WorkflowHandle>> StartAsync(WorkflowDefinition definition, RunScope scope, InputSnapshot input, CancellationToken ct = default);
    Task<CommandResult<WorkflowHandle>> ResumeAsync(CheckpointRef checkpoint, RunScope scope, CancellationToken ct = default);
    Task<CommandResult> CancelAsync(RunScope scope, CancellationToken ct = default);
}

public interface IAgentRuntime
{
    Task<CommandResult<ModelTurnResult>> InvokeAsync(ModelTurnRequest request, ProviderCapabilityProfileDto profile, CancellationToken ct = default);
}

/// <summary>
/// Model / machine-translation capability used by the automation stages. Calls return Rejected when nothing is configured
/// or the provider fails, so a stage can report "unavailable" instead of pretending it drafted or translated something.
/// </summary>
public interface IWorkflowAssistant
{
    Task<CommandResult<DraftedModule>> DraftModuleAsync(DraftModuleRequest request, CancellationToken ct = default);

    /// <summary>Translates the exact source texts collected from the current draft, not a manual rebuilt from the library.</summary>
    Task<CommandResult<int>> TranslateMissingAsync(IReadOnlyList<string> sourceTexts,
        IReadOnlyList<string> languages, CancellationToken ct = default);
}

/// <summary>Blocks drafted for one module plus the documents the model said it used.</summary>
public sealed record DraftedModule(IReadOnlyList<ManualStudio.Core.Content.Block> Blocks,
    IReadOnlyList<string> Sources);

public interface IToolDispatcher
{
    Task<CommandResult<ToolExecutionResult>> ExecuteAsync(ToolRequest request, RunScope scope, CancellationToken ct = default);
}

public interface IToolRegistry
{
    IReadOnlyList<ToolDescriptor> Tools { get; }
    void Register(ToolDescriptor descriptor);
    ToolDescriptor? Find(string name);
}

public sealed record ToolDescriptor(string Name, string Version, ToolPermission Permission, string InputSchemaJson,
    string OutputSchemaJson, TimeSpan Timeout, bool Idempotent, int MaxResultBytes);

public static class HostOnlyTools
{
    public const string ApprovePackage = "ApprovePackage";
    public const string PublishKnowledge = "PublishKnowledge";
    public const string ApplyBusinessChangeSet = "ApplyBusinessChangeSet";
    public const string PublishManual = "PublishManual";
    public const string RestoreBackup = "RestoreBackup";
    public const string DeleteData = "DeleteData";

    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.Ordinal)
    {
        ApprovePackage, PublishKnowledge, ApplyBusinessChangeSet, PublishManual, RestoreBackup, DeleteData,
    };

    public static bool IsHostOnly(string name) => Names.Contains(name);
}
