using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Core.Model;
using ManualStudio.Data.Translation;
using Xunit;

namespace ManualStudio.Tests;

/// <summary>
/// The single-job rules that decide whether a translation may be delivered: placeholders must survive, and an unrun
/// safety check is a "needs confirmation", never a pass.
/// </summary>
public sealed class TranslationJobTests
{
    [Fact]
    public void Variables_and_pending_markers_are_extracted()
    {
        var tokens = PlaceholderGuard.Tokens("壓力 {PRESSURE} 超過上限【待確認】");
        Assert.Equal(["{PRESSURE}", "【待確認】"], tokens);
    }

    [Fact]
    public void Translation_that_keeps_the_tokens_is_accepted()
    {
        Assert.Empty(PlaceholderGuard.Verify("壓力 {PRESSURE} 過高【待確認】", "Pressure {PRESSURE} too high【待確認】"));
    }

    [Fact]
    public void Lost_or_invented_tokens_are_reported()
    {
        var lost = PlaceholderGuard.Verify("壓力 {PRESSURE}", "Pressure too high");
        Assert.Contains(lost, problem => problem.Contains("缺少", StringComparison.Ordinal) &&
                                         problem.Contains("{PRESSURE}", StringComparison.Ordinal));

        var invented = PlaceholderGuard.Verify("壓力過高", "Pressure {OTHER} too high");
        Assert.Contains(invented, problem => problem.Contains("多出", StringComparison.Ordinal));
    }

    [Fact]
    public void Missing_segments_or_broken_placeholders_block_the_job()
    {
        var incomplete = TranslationJobEvaluator.Evaluate(2, [], SafetyStatus.Passed);
        Assert.Equal(TranslationJobStatus.Blocked, incomplete.Status);
        Assert.Contains(incomplete.Reasons, reason => reason.Contains("2 段", StringComparison.Ordinal));

        var broken = TranslationJobEvaluator.Evaluate(0, ["en：缺少「{X}」"], SafetyStatus.Passed);
        Assert.Equal(TranslationJobStatus.Blocked, broken.Status);
    }

    [Fact]
    public void Blocking_safety_finding_blocks_the_job()
    {
        var evaluation = TranslationJobEvaluator.Evaluate(0, [], SafetyStatus.Blocked);
        Assert.Equal(TranslationJobStatus.Blocked, evaluation.Status);
        Assert.Contains(evaluation.Reasons, reason => reason.Contains("阻断", StringComparison.Ordinal));
    }

    [Fact]
    public void Warnings_require_human_confirmation()
    {
        var evaluation = TranslationJobEvaluator.Evaluate(0, [], SafetyStatus.Warnings);
        Assert.Equal(TranslationJobStatus.NeedsConfirmation, evaluation.Status);
    }

    [Fact]
    public void Unrun_safety_check_requires_human_confirmation_instead_of_passing()
    {
        var evaluation = TranslationJobEvaluator.Evaluate(0, [], SafetyStatus.Unavailable);
        Assert.Equal(TranslationJobStatus.NeedsConfirmation, evaluation.Status);
        Assert.Contains(evaluation.Reasons, reason => reason.Contains("未执行", StringComparison.Ordinal));
    }

    [Fact]
    public void Complete_translation_with_a_passing_check_is_completed()
    {
        var evaluation = TranslationJobEvaluator.Evaluate(0, [], SafetyStatus.Passed);
        Assert.Equal(TranslationJobStatus.Completed, evaluation.Status);
        Assert.Empty(evaluation.Reasons);
    }

    [Fact]
    public void Output_hash_is_stable_regardless_of_dictionary_order()
    {
        var first = new TranslationRunResult(new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            ["en"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["a"] = "A", ["b"] = "B" },
        });
        var second = new TranslationRunResult(new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            ["en"] = new Dictionary<string, string>(StringComparer.Ordinal) { ["b"] = "B", ["a"] = "A" },
        });

        Assert.Equal(Hash(first), Hash(second));
    }

    [Fact]
    public void Ignored_glossary_terms_are_reported_as_notes_not_blockers()
    {
        var term = new Term { Source = "伺服", Translations = new Dictionary<string, string> { ["en"] = "servo" } };

        var conflicts = TermConflictDetector.Detect([term], "en", [("伺服馬達", "motor")]);
        var compliant = TermConflictDetector.Detect([term], "en", [("伺服馬達", "servo motor")]);
        var unrelated = TermConflictDetector.Detect([term], "en", [("警報", "alarm")]);

        Assert.Single(conflicts);
        Assert.Contains(conflicts, conflict => conflict.Contains("servo", StringComparison.Ordinal));
        Assert.Empty(compliant);
        Assert.Empty(unrelated);
    }

    private static string Hash(TranslationRunResult run) =>
        CanonicalJson.HashJson(TranslationJobService.SerializeOutput(run.ByLanguage));
}
