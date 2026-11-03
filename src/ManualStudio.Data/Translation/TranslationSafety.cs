using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Core.Model;
using ManualStudio.Translation;

namespace ManualStudio.Data.Translation;

public enum SafetyStatus
{
    Passed,
    Warnings,
    Blocked,

    /// <summary>No checker ran (model not configured or failed). Never treated as "passed".</summary>
    Unavailable,
}

public enum SafetySeverity
{
    Info,
    Warning,
    Blocking,
}

public sealed record SafetyFinding(string Language, string Source, string Target, string Reason, SafetySeverity Severity);

public sealed record SafetyReport(SafetyStatus Status, IReadOnlyList<SafetyFinding> Findings)
{
    public static readonly SafetyReport Unavailable = new(SafetyStatus.Unavailable, []);
    public static readonly SafetyReport Passed = new(SafetyStatus.Passed, []);
}

public sealed record TranslationSample(string Language, string Source, string Target);

/// <summary>
/// Checks translated text for inappropriate or misleading wording. The default implementation reports Unavailable: this
/// product never pretends a moderation step ran when no model is configured.
/// </summary>
public interface ITranslationSafetyChecker
{
    Task<CommandResult<SafetyReport>> CheckAsync(IReadOnlyList<TranslationSample> samples, CancellationToken ct = default);
}

public sealed class UnavailableSafetyChecker : ITranslationSafetyChecker
{
    public Task<CommandResult<SafetyReport>> CheckAsync(IReadOnlyList<TranslationSample> samples,
        CancellationToken ct = default) =>
        Task.FromResult(CommandResult<SafetyReport>.Ok(SafetyReport.Unavailable));
}

/// <summary>
/// Runs one translation job: a single call over the whole manual, one glossary, one output. The runner is an interface so
/// the job logic (atomic output, placeholder checks, safety decision) is testable without a provider.
/// </summary>
public interface ITranslationRunner
{
    Task<CommandResult<TranslationRunResult>> TranslateAsync(Manual manual, IReadOnlyList<string> languages,
        string? author, IProgress<TranslationProgress>? progress = null, CancellationToken ct = default);
}

/// <summary>Everything a job produced: language → source text → translated text.</summary>
public sealed record TranslationRunResult(
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ByLanguage);
