using ManualStudio.Automation.Contracts.Common;

namespace ManualStudio.Automation.Contracts.Jobs;

public enum WorkPackageStatus
{
    Created,
    Running,
    WaitingForInput,
    AwaitingReview,
    ReadyToPublish,
    Publishing,
    Completed,
    Paused,
    Failed,
    Cancelled,
    RecoveryRequired,
}

public enum AutomationStage
{
    Ingest,
    Extract,
    ResolveProfile,
    Assemble,
    ResolveHmi,
    DraftContent,
    Translate,
    Validate,
    PrepareReview,
    Publish,
}

public enum StepStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    WaitingForInput,
    Superseded,
}

public enum ModelRequestStatus
{
    Requested,
    Succeeded,
    Failed,
    Cancelled,
    UnknownOutcome,
}

public enum ActorKind
{
    Human,
    Workflow,
    Migration,
    Recovery,
}

/// <summary>Host-established identity. Never deserialized from model output.</summary>
public sealed record ActorContext(ActorKind Kind, string ActorId, string DisplayName, string? SessionId = null)
{
    public static ActorContext System(string id) => new(ActorKind.Workflow, id, id);
}

/// <summary>Host-injected execution scope; none of these fields may come from an LLM response.</summary>
public sealed record RunScope(
    Guid WorkPackageId,
    Guid RunId,
    long RunGeneration,
    long FenceToken,
    Guid? StepId,
    ActorContext Actor,
    string SourceSetHash,
    Guid? DraftRevisionId = null,
    Guid? KnowledgeReleaseId = null,
    CancellationToken CancellationToken = default);

public sealed record RunHandle(Guid WorkPackageId, Guid RunId, long RunGeneration, long FenceToken, WorkPackageStatus Status);

public sealed record TaskEvent(long Sequence, Guid WorkPackageId, Guid RunId, string Type, string Message, DateTime AtUtc, string? PayloadJson = null);

public sealed record CreateTaskCommand(
    string Name,
    int TargetMachineId,
    string? TargetProfileJson,
    IReadOnlyList<string> Languages,
    int? TemplateId,
    Guid OutputRootId,
    string DataPolicyJson);

/// <summary>One human-verified fact supplied inline (e.g. a voltage and its role) to resolve a WaitingForInput conflict.</summary>
public sealed record VerifiedFactInput(string Field, string Value, string? Unit, string Role);

public sealed record WorkPackageSummary(
    Guid Id,
    string Name,
    WorkPackageStatus Status,
    AutomationStage CurrentStage,
    long RunGeneration,
    Guid? CurrentRunId,
    int TargetMachineId,
    string? CurrentDraftRevisionId,
    string SourceSetHash,
    int OpenIssueCount,
    int PendingReviewCount,
    string? LastErrorCode,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    long RowVersion);

public sealed record TaskStatusDto(
    WorkPackageSummary Summary,
    IReadOnlyList<StepStatusDto> Steps,
    IReadOnlyList<TaskIssueDto> Issues,
    ModelUsageDto Usage,
    TimeSpan Elapsed);

public sealed record StepStatusDto(
    Guid StepId,
    string StepKey,
    StepStatus Status,
    int AttemptNo,
    string InputHash,
    string? OutputHash,
    string? ErrorCode,
    DateTime StartedAtUtc,
    DateTime? CompletedAtUtc,
    long FenceToken);

public sealed record TaskIssueDto(
    Guid Id,
    string Code,
    string Severity,
    string Message,
    Guid? NodeKey,
    Guid? EvidenceId,
    bool Blocking,
    DateTime CreatedAtUtc);

public sealed record ModelUsageDto(long InputTokens, long OutputTokens, int Requests, bool UsageUnknown)
{
    public static ModelUsageDto Empty { get; } = new(0, 0, 0, true);
}

public sealed record AddSourceCommand(
    Guid WorkPackageId,
    string DisplayName,
    SourceRole Role,
    string MediaType,
    Stream Content,
    string PrivacyClass,
    string DeclaredAuthorityScopeJson,
    string? Sha256Hint = null);

public enum SourceRole
{
    ReferenceManual,
    Spec,
    Bom,
    PlcComments,
    AlarmList,
    HmiScreenshot,
    HmiTextTable,
    ExplanationSource,
    Other,
}

public sealed record SourceRevisionSummary(
    Guid SourceArtifactId,
    Guid SourceRevisionId,
    int RevisionNo,
    string DisplayName,
    SourceRole Role,
    string BlobHash,
    long ByteLength,
    string MediaType,
    string ParserVersion,
    string PrivacyClass,
    bool IsNew,
    DateTime CreatedAtUtc);

public sealed record OutputRoot(Guid Id, string DisplayName, string AuthorizedPath);

public sealed record WorkflowDefinition(
    string Name,
    string Version,
    IReadOnlyList<string> StepKeys,
    string PolicyVersion,
    int MaxQualityRevisionRounds = 2);

public sealed record WorkflowHandle(Guid RunId, string SessionId, string WorkflowVersion, string? CheckpointId);

public sealed record CheckpointRef(Guid RunId, string SessionId, string CheckpointId, string WorkflowVersion, string PayloadHash);

public sealed record RunLease(Guid RunId, string WorkerId, long FenceToken, DateTime ExpiresAtUtc, long RowVersion);

public sealed record RunBudget(int MaxModelCalls, int MaxToolCalls, TimeSpan MaxDuration, long MaxInputTokens, long MaxOutputTokens);

public sealed class InvalidStateTransitionException(WorkPackageStatus from, WorkPackageStatus to)
    : InvalidOperationException($"不允许的工作包状态转换：{from} → {to}");

/// <summary>Single definition of the lifecycle; persistence and UI must use it instead of ad-hoc flags.</summary>
public static class WorkflowStateMachine
{
    private static readonly Dictionary<WorkPackageStatus, WorkPackageStatus[]> Allowed = new()
    {
        [WorkPackageStatus.Created] = [WorkPackageStatus.Running, WorkPackageStatus.Cancelled],
        [WorkPackageStatus.Running] =
        [
            WorkPackageStatus.WaitingForInput, WorkPackageStatus.AwaitingReview, WorkPackageStatus.Paused,
            WorkPackageStatus.Failed, WorkPackageStatus.Cancelled, WorkPackageStatus.RecoveryRequired,
        ],
        [WorkPackageStatus.WaitingForInput] =
            [WorkPackageStatus.Running, WorkPackageStatus.Cancelled, WorkPackageStatus.Failed],
        [WorkPackageStatus.AwaitingReview] =
        [
            WorkPackageStatus.Running, WorkPackageStatus.ReadyToPublish, WorkPackageStatus.Cancelled,
            WorkPackageStatus.Failed,
        ],
        [WorkPackageStatus.ReadyToPublish] =
            [WorkPackageStatus.Publishing, WorkPackageStatus.AwaitingReview, WorkPackageStatus.Cancelled],
        [WorkPackageStatus.Publishing] =
            [WorkPackageStatus.Completed, WorkPackageStatus.Failed, WorkPackageStatus.RecoveryRequired],
        [WorkPackageStatus.Paused] = [WorkPackageStatus.Running, WorkPackageStatus.Cancelled],
        [WorkPackageStatus.Failed] = [WorkPackageStatus.Running, WorkPackageStatus.Cancelled],
        [WorkPackageStatus.RecoveryRequired] = [WorkPackageStatus.Running, WorkPackageStatus.Failed, WorkPackageStatus.Cancelled],
        [WorkPackageStatus.Cancelled] = [],
        [WorkPackageStatus.Completed] = [WorkPackageStatus.Running],
    };

    public static bool CanTransition(WorkPackageStatus from, WorkPackageStatus to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public static WorkPackageStatus Transition(WorkPackageStatus from, WorkPackageStatus to) =>
        CanTransition(from, to) ? to : throw new InvalidStateTransitionException(from, to);

    public static bool IsTerminal(WorkPackageStatus status) => status == WorkPackageStatus.Completed;

    private static readonly Dictionary<StepStatus, StepStatus[]> StepAllowed = new()
    {
        [StepStatus.Pending] = [StepStatus.Running, StepStatus.Cancelled, StepStatus.Superseded],
        [StepStatus.Running] =
        [
            StepStatus.Succeeded, StepStatus.Failed, StepStatus.Cancelled, StepStatus.WaitingForInput,
            StepStatus.Superseded,
        ],
        [StepStatus.WaitingForInput] = [StepStatus.Running, StepStatus.Cancelled, StepStatus.Superseded],
        [StepStatus.Succeeded] = [],
        [StepStatus.Failed] = [StepStatus.Running, StepStatus.Superseded],
        [StepStatus.Cancelled] = [],
        [StepStatus.Superseded] = [],
    };

    public static bool CanTransition(StepStatus from, StepStatus to) =>
        StepAllowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public static StepStatus Transition(StepStatus from, StepStatus to) =>
        CanTransition(from, to) ? to : throw new InvalidOperationException($"不允许的步骤状态转换：{from} → {to}");
}
