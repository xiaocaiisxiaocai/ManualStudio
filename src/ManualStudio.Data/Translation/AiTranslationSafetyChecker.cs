using System.Net.Http;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Data.Services;

namespace ManualStudio.Data.Translation;

/// <summary>
/// AI-backed content moderation for translated manuals. It only reports; a blocking finding stops the job from being
/// delivered, a warning parks it for human confirmation, and a missing or failing model is reported as Unavailable
/// instead of silently counting as "checked and fine".
/// </summary>
public sealed class AiTranslationSafetyChecker(AiService ai) : ITranslationSafetyChecker
{
    public async Task<CommandResult<SafetyReport>> CheckAsync(IReadOnlyList<TranslationSample> samples,
        CancellationToken ct = default)
    {
        if (samples.Count == 0) return CommandResult<SafetyReport>.Ok(SafetyReport.Passed);
        var findings = new List<SafetyFinding>();
        foreach (var group in samples.GroupBy(sample => sample.Language, StringComparer.Ordinal))
        {
            var pairs = group.Select(sample => (sample.Source, sample.Target)).ToList();
            try
            {
                var hits = await ai.CheckTranslationSafetyAsync(group.Key, pairs, ct);
                foreach (var hit in hits)
                {
                    if (hit.Index < 1 || hit.Index > pairs.Count) continue;
                    var sample = pairs[hit.Index - 1];
                    findings.Add(new SafetyFinding(group.Key, sample.Source, sample.Target, hit.Problem,
                        hit.Severity.Contains("block", StringComparison.OrdinalIgnoreCase)
                            ? SafetySeverity.Blocking
                            : SafetySeverity.Warning));
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                                       && ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
            {
                return CommandResult<SafetyReport>.Rejected(AutomationErrorCodes.ProviderUnavailable,
                    "AI 合规检查不可用：" + ex.Message);
            }
        }
        var status = findings.Any(finding => finding.Severity == SafetySeverity.Blocking)
            ? SafetyStatus.Blocked
            : findings.Count > 0 ? SafetyStatus.Warnings : SafetyStatus.Passed;
        return CommandResult<SafetyReport>.Ok(new SafetyReport(status, findings));
    }
}
