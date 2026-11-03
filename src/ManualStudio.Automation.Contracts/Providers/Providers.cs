namespace ManualStudio.Automation.Contracts.Providers;

public enum ProviderProtocol
{
    ChatCompletions,
    Responses,
}

public enum CapabilityStatus
{
    Supported,
    Unsupported,
    Unverified,
    Degraded,
}

public enum CapabilityEvidenceKind
{
    Live,
    Mock,
    None,
}

public static class CapabilityKeys
{
    public const string Text = "text";
    public const string SystemRole = "systemRole";
    public const string JsonObject = "jsonObject";
    public const string JsonSchema = "jsonSchema";
    public const string ToolCall = "toolCall";
    public const string ParallelTools = "parallelTools";
    public const string Streaming = "streaming";
    public const string Vision = "vision";
    public const string Embedding = "embedding";
    public const string ClientCancellation = "clientCancellation";
    public const string ServerCancellation = "serverCancellation";
    public const string Usage = "usage";
}

public sealed record CapabilityEvidence(
    CapabilityStatus Status,
    CapabilityEvidenceKind EvidenceKind,
    string? TestId,
    DateTime? TestedAtUtc,
    string Notes)
{
    public static CapabilityEvidence Unverified(string note) =>
        new(CapabilityStatus.Unverified, CapabilityEvidenceKind.None, null, null, note);

    public static CapabilityEvidence Mock(string testId, string note) =>
        new(CapabilityStatus.Supported, CapabilityEvidenceKind.Mock, testId, DateTime.UtcNow, note);
}

public sealed record ProviderClientVersion(string Package, string Version);

public sealed record ProviderCapabilityProfileDto(
    Guid Id,
    string ProfileKind,
    int ConfigurationRevision,
    string EndpointFingerprint,
    string Model,
    ProviderProtocol Protocol,
    IReadOnlyList<ProviderClientVersion> ClientVersions,
    string ProbeVersion,
    IReadOnlyDictionary<string, CapabilityEvidence> Capabilities,
    DateTime TestedAtUtc,
    string ExpiryPolicy,
    string? LastErrorCode)
{
    public CapabilityEvidence? Get(string key) => Capabilities.GetValueOrDefault(key);

    public bool Supports(string key) =>
        Capabilities.GetValueOrDefault(key) is { Status: CapabilityStatus.Supported, EvidenceKind: CapabilityEvidenceKind.Live };
}

/// <summary>Runtime profile must be backed by Live evidence; Mock never activates a production capability.</summary>
public static class ProviderProfileRules
{
    /// <summary>
    /// What the automation actually needs: plain text plus one structured-output mode (JSON object, JSON schema or tools).
    /// One unrelated Live capability is not enough to activate a profile for drafting.
    /// </summary>
    public static readonly IReadOnlyList<string> RequiredCapabilityKeys = [CapabilityKeys.Text];

    public static readonly IReadOnlyList<string> StructuredOutputKeys =
        [CapabilityKeys.JsonObject, CapabilityKeys.JsonSchema, CapabilityKeys.ToolCall];

    public static bool CanActivate(ProviderCapabilityProfileDto profile, DateTime now) =>
        profile.ProfileKind == "Runtime" &&
        !string.IsNullOrWhiteSpace(profile.Model) &&
        ByteHashIsSha256(profile.EndpointFingerprint) &&
        // An empty or wholly unverified capability table proves nothing; the capabilities this workflow uses must be Live.
        profile.Capabilities.Count > 0 &&
        RequiredCapabilityKeys.All(key => IsLive(profile, key)) &&
        StructuredOutputKeys.Any(key => IsLive(profile, key)) &&
        profile.Capabilities.Values.All(c => c.Status != CapabilityStatus.Supported
            || c.EvidenceKind == CapabilityEvidenceKind.Live) &&
        !Expired(profile, now);

    private static bool IsLive(ProviderCapabilityProfileDto profile, string key) =>
        profile.Capabilities.GetValueOrDefault(key) is { Status: CapabilityStatus.Supported, EvidenceKind: CapabilityEvidenceKind.Live };

    public static bool ByteHashIsSha256(string value) =>
        value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool Expired(ProviderCapabilityProfileDto profile, DateTime now) =>
        profile.TestedAtUtc.AddDays(30) < now;
}

public sealed record ModelTurnRequest(
    Guid RunId,
    Guid StepId,
    string PromptVersion,
    IReadOnlyList<string> Messages,
    string? JsonSchema,
    IReadOnlyList<string> AllowedToolNames,
    int MaxOutputCharacters,
    TimeSpan Timeout);

public enum ModelFinishReason
{
    Stop,
    Length,
    Refused,
    ToolCalls,
    Cancelled,
    TransportFailure,
    Unknown,
}

public sealed record ModelTurnResult(
    ModelFinishReason FinishReason,
    string? RawOutput,
    IReadOnlyDictionary<string, object?>? ValidatedJson,
    long? InputTokens,
    long? OutputTokens,
    string? RequestId,
    string? ErrorCode,
    bool UsageUnknown,
    IReadOnlyList<string> ToolCalls);

public enum ToolPermission
{
    Read,
    DraftWrite,
    Deterministic,
    HostOnly,
}

public sealed record ToolRequest(string ToolName, string ArgumentsJson, string IdempotencyKey, long ExpectedVersion);

public enum ToolResultStatus
{
    Success,
    AlreadyApplied,
    Rejected,
    TransientFailure,
    PermanentFailure,
    UnknownOutcome,
    Cancelled,
}

public sealed record ToolExecutionResult(ToolResultStatus Status, string? ResultJson, string? MutationId, string? ErrorCode, string? Message);

public sealed record ProviderProbeResult(
    string ProbeId,
    CapabilityStatus Status,
    CapabilityEvidenceKind EvidenceKind,
    string InputSummary,
    string ResultSummary,
    DateTime TestedAtUtc,
    string? Limitation);
