namespace ManualStudio.Automation.Contracts.Common;

/// <summary>
/// Product defaults for automation. These are initial values, not measured service-level promises.
/// Every real run records actual usage and elapsed time; budgets are enforced by the runtime.
/// </summary>
public static class AutomationLimits
{
    public const string WorkflowVersion = "manualstudio.automation.workflow.v1";
    public const string PolicyVersion = "manualstudio.automation.policy.v1";
    public const string PromptVersion = "manualstudio.automation.prompts.v1";

    public const int MaxModelCallsPerRun = 60;
    public const int MaxToolCallsPerRun = 500;
    public const int MaxFormatCorrections = 1;
    public const int MaxQualityRevisionRounds = 2;
    public const int MaxPromptCharacters = 24_000;
    public const int MaxModelOutputCharacters = 32_000;
    public static readonly TimeSpan ModelTurnTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RunLeaseDuration = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MaxRunDuration = TimeSpan.FromHours(4);
    public const int MaxParallelModelSections = 2;
    public const int MaxEvidenceItemsPerQuery = 200;
    public const int MaxChunkCharacters = 12_000;

    /// <summary>Production provider profiles need Live evidence; Mock only proves local branches.</summary>
    public const bool RequiresLiveEvidenceForRuntimeProfile = true;
}
