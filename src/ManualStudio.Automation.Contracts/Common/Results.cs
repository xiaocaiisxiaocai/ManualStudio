namespace ManualStudio.Automation.Contracts.Common;

public enum CommandStatus
{
    Success,
    AlreadyApplied,
    Rejected,
    Conflict,
    TransientFailure,
    PermanentFailure,
    UnknownOutcome,
    Cancelled,
}

public sealed record CommandResult(
    CommandStatus Status,
    string? ErrorCode = null,
    string? Message = null,
    TimeSpan? RetryAfter = null,
    long? CurrentVersion = null,
    string? RecoveryReference = null)
{
    public bool IsSuccess => Status is CommandStatus.Success or CommandStatus.AlreadyApplied;

    public static CommandResult Ok() => new(CommandStatus.Success);
    public static CommandResult Already() => new(CommandStatus.AlreadyApplied);
    public static CommandResult Rejected(string code, string message) => new(CommandStatus.Rejected, code, message);
    public static CommandResult Conflict(string code, string message, long? currentVersion = null) =>
        new(CommandStatus.Conflict, code, message, CurrentVersion: currentVersion);
    public static CommandResult Permanent(string code, string message) => new(CommandStatus.PermanentFailure, code, message);
    public static CommandResult Transient(string code, string message, TimeSpan? retryAfter = null) =>
        new(CommandStatus.TransientFailure, code, message, retryAfter);
    public static CommandResult Unknown(string code, string message, string? recoveryReference = null) =>
        new(CommandStatus.UnknownOutcome, code, message, RecoveryReference: recoveryReference);
    public static CommandResult Cancelled(string? message = null) => new(CommandStatus.Cancelled, AutomationErrorCodes.RunCancelled, message);
}

/// <summary>Application command envelope. Queries distinguish NotFound from unavailable via <see cref="ErrorCode"/>.</summary>
public sealed record CommandResult<T>(
    CommandStatus Status,
    T? Value = default,
    string? ErrorCode = null,
    string? Message = null,
    TimeSpan? RetryAfter = null,
    long? CurrentVersion = null,
    string? RecoveryReference = null)
{
    public bool IsSuccess => Status is CommandStatus.Success or CommandStatus.AlreadyApplied;

    public static CommandResult<T> Ok(T value) => new(CommandStatus.Success, value);
    public static CommandResult<T> Already(T value) => new(CommandStatus.AlreadyApplied, value);
    public static CommandResult<T> Rejected(string code, string message, T? value = default) =>
        new(CommandStatus.Rejected, value, code, message);
    public static CommandResult<T> Conflict(string code, string message, long? currentVersion = null) =>
        new(CommandStatus.Conflict, default, code, message, CurrentVersion: currentVersion);
    public static CommandResult<T> Permanent(string code, string message) =>
        new(CommandStatus.PermanentFailure, default, code, message);
    public static CommandResult<T> Transient(string code, string message, TimeSpan? retryAfter = null) =>
        new(CommandStatus.TransientFailure, default, code, message, retryAfter);
    public static CommandResult<T> Unknown(string code, string message, string? recoveryReference = null) =>
        new(CommandStatus.UnknownOutcome, default, code, message, RecoveryReference: recoveryReference);
    public static CommandResult<T> Cancelled(string? message = null) =>
        new(CommandStatus.Cancelled, default, AutomationErrorCodes.RunCancelled, message);
}

/// <summary>Stable codes used for branching; user-facing messages stay in Chinese.</summary>
public static class AutomationErrorCodes
{
    public const string NotFound = "not-found";
    public const string Forbidden = "forbidden";

    public const string SourceUnsupported = "source.unsupported";
    public const string SourceChanged = "source.changed";
    public const string SourceInvalid = "source.invalid";
    public const string SourceRestricted = "source.restricted";
    public const string SourceParseFailed = "source.parse-failed";

    public const string EvidenceMissing = "evidence.missing";
    public const string EvidenceHashMismatch = "evidence.hash-mismatch";
    public const string EvidenceCoverageIncomplete = "evidence.coverage-incomplete";
    public const string FactConflict = "fact.conflict";

    public const string KnowledgeAmbiguous = "knowledge.ambiguous";
    public const string KnowledgeMissingContext = "knowledge.missing-context";
    public const string KnowledgeOppositeRisk = "knowledge.opposite-risk";
    public const string KnowledgeStale = "knowledge.stale";
    public const string KnowledgeAliasConflict = "knowledge.alias-conflict";

    public const string ProviderAuthentication = "provider.authentication";
    public const string ProviderRateLimited = "provider.rate-limited";
    public const string ProviderUnavailable = "provider.unavailable";
    public const string ProviderCapabilityUnverified = "provider.capability-unverified";

    public const string ModelRefused = "model.refused";
    public const string ModelIncomplete = "model.incomplete";
    public const string ModelInvalidJson = "model.invalid-json";
    public const string ModelInvalidReference = "model.invalid-reference";
    public const string ModelLiteralChanged = "model.literal-changed";

    public const string RunLeaseLost = "run.lease-lost";
    public const string RunCancelled = "run.cancelled";
    public const string RunBudgetExceeded = "run.budget-exceeded";
    public const string RunCheckpointIncompatible = "run.checkpoint-incompatible";
    public const string RunUnknownOutcome = "run.unknown-outcome";

    public const string DraftStale = "draft.stale";
    public const string DraftNotFound = "draft.not-found";

    public const string ReviewConflict = "review.conflict";
    public const string ReviewRevoked = "review.revoked";
    public const string ReviewPackageMismatch = "review.package-mismatch";
    public const string ReviewBlocked = "review.blocked";

    public const string PublicationPathConflict = "publication.path-conflict";
    public const string PublicationArtifactMismatch = "publication.artifact-mismatch";
    public const string PublicationDbCommitted = "publication.db-committed";
    public const string PublicationRecoveryRequired = "publication.recovery-required";

    public const string BackupIncomplete = "backup.incomplete";
    public const string BackupHashMismatch = "backup.hash-mismatch";
    public const string BackupUnsupportedVersion = "backup.unsupported-version";
}
