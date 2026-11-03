using System.Text.RegularExpressions;

namespace ManualStudio.Data.Translation;

/// <summary>
/// Variables and the pending-confirmation marker must survive translation untouched. They are the only parts of a segment
/// that carry meaning to the renderer, so a translation that drops or invents one is rejected instead of delivered.
/// </summary>
public static class PlaceholderGuard
{
    public const string PendingMarker = "【待確認】";
    public const string PendingMarkerSimplified = "【待确认】";

    private static readonly Regex BraceToken = new(@"\{[^{}\s]{1,40}\}", RegexOptions.Compiled);

    public static IReadOnlyList<string> Tokens(string text)
    {
        var tokens = BraceToken.Matches(text).Select(match => match.Value).ToList();
        if (text.Contains(PendingMarker, StringComparison.Ordinal)) tokens.Add(PendingMarker);
        if (text.Contains(PendingMarkerSimplified, StringComparison.Ordinal)) tokens.Add(PendingMarkerSimplified);
        return tokens.Distinct(StringComparer.Ordinal).OrderBy(token => token, StringComparer.Ordinal).ToList();
    }

    /// <summary>Returns one message per token that was lost or invented; an empty list means the segment is intact.</summary>
    public static IReadOnlyList<string> Verify(string source, string target)
    {
        var expected = Tokens(source);
        var actual = Tokens(target).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var token in expected.Where(token => !actual.Contains(token)))
            problems.Add($"缺少「{token}」");
        foreach (var token in actual.Where(token => !expected.Contains(token, StringComparer.Ordinal)))
            problems.Add($"多出「{token}」");
        return problems;
    }
}

public enum TranslationJobStatus
{
    Completed,
    NeedsConfirmation,
    Blocked,
    Unavailable,
}

public sealed record TranslationJobEvaluation(TranslationJobStatus Status, IReadOnlyList<string> Reasons);

/// <summary>
/// Decides whether one translation job may be delivered. Completeness, placeholder integrity and the safety report are
/// combined in one place so the job record and the tests cannot disagree.
/// </summary>
public static class TranslationJobEvaluator
{
    public static TranslationJobEvaluation Evaluate(int missingSegments, IReadOnlyList<string> placeholderProblems,
        SafetyStatus safety)
    {
        var reasons = new List<string>();
        if (missingSegments > 0) reasons.Add($"{missingSegments} 段没有译文");
        reasons.AddRange(placeholderProblems);
        if (safety == SafetyStatus.Blocked) reasons.Add("合规检查命中阻断项");

        if (missingSegments > 0 || placeholderProblems.Count > 0 || safety == SafetyStatus.Blocked)
            return new TranslationJobEvaluation(TranslationJobStatus.Blocked, reasons);
        if (safety == SafetyStatus.Warnings)
        {
            reasons.Add("合规检查有警告，需人工确认");
            return new TranslationJobEvaluation(TranslationJobStatus.NeedsConfirmation, reasons);
        }
        if (safety == SafetyStatus.Unavailable)
        {
            reasons.Add("未执行 AI 合规检查，需人工确认");
            return new TranslationJobEvaluation(TranslationJobStatus.NeedsConfirmation, reasons);
        }
        return new TranslationJobEvaluation(TranslationJobStatus.Completed, reasons);
    }
}
