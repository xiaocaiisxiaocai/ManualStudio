using System.Net.Http;
using System.Text.Json;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Core.Json;
using ManualStudio.Core.Model;
using ManualStudio.Data.Services;
using ManualStudio.Translation;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Translation;

public sealed record TranslationJobResult(
    Guid JobId,
    TranslationJobStatus Status,
    int SegmentCount,
    int MissingCount,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<SafetyFinding> Findings,
    string? OutputHash,
    IReadOnlyList<string> Notes);

/// <summary>One row of the job history shown on the translation page.</summary>
public sealed record TranslationJobSummary(
    Guid JobId,
    string Status,
    IReadOnlyList<string> Languages,
    int SegmentCount,
    int MissingCount,
    string? OutputHash,
    DateTime CreatedAtUtc,
    IReadOnlyList<string> Reasons)
{
    /// <summary>Readable reasons; binding the list itself would print the CLR type name in the UI.</summary>
    public string ReasonText => Reasons.Count == 0 ? "" : string.Join("；", Reasons);
}

/// <summary>
/// Runs one translation job for a whole manual: one call, one glossary, one output document. The job is only stored with an
/// output when every segment is translated, every placeholder survives, and the safety report does not block it.
/// </summary>
public sealed class TranslationJobService(DataContextFactory factory, ManualService manuals,
    TranslationService translation, ITranslationRunner runner, ITranslationSafetyChecker safety,
    IDocumentTranslationEngine? documentEngine = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] AllowedTargets = ["en", "th", "vi"];

    public async Task<CommandResult<TranslationJobResult>> RunAsync(int manualId, IReadOnlyList<string> languages,
        ActorContext actor, IProgress<TranslationProgress>? progress = null, CancellationToken ct = default)
    {
        if (actor.Kind != ActorKind.Human)
            return CommandResult<TranslationJobResult>.Rejected(AutomationErrorCodes.Forbidden,
                "整份翻译必须由真实用户发起。");
        var manual = manuals.Load(manualId);
        if (manual is null)
            return CommandResult<TranslationJobResult>.Rejected(AutomationErrorCodes.NotFound, "找不到手册。");
        var targets = languages.Where(l => l != ManualLanguages.Source).Distinct(StringComparer.Ordinal).ToList();
        if (targets.Count == 0)
            return CommandResult<TranslationJobResult>.Rejected(AutomationErrorCodes.SourceInvalid,
                "没有需要翻译的目标语言（原文为 zh-TW）。");
        var unsupported = targets.Where(l => !AllowedTargets.Contains(l)).ToList();
        if (unsupported.Count > 0)
            return CommandResult<TranslationJobResult>.Rejected(AutomationErrorCodes.SourceInvalid,
                "不支持的语言：" + string.Join("、", unsupported));
        var sources = translation.Segments(manual).Select(row => row.Segment.Text)
            .Distinct(StringComparer.Ordinal).ToList();
        if (sources.Count == 0)
            return CommandResult<TranslationJobResult>.Rejected(AutomationErrorCodes.SourceInvalid,
                "手册没有可翻译的文字。");

        // Plan B: whole-document context first. Gaps left by it are filled sentence by sentence, so a missing Cloud
        // document capability degrades to the old path instead of failing the job.
        var notes = new List<string>();
        if (documentEngine is not null)
        {
            var context = await documentEngine.RunAsync(manual, targets, actor.DisplayName, ct);
            notes.Add(context.IsSuccess
                ? $"整份文档语境：{context.Value!.ImportedPairs} 句"
                : "整份文档接口不可用，已改用句子批译：" + (context.Message ?? "原因未知"));
        }

        var run = await runner.TranslateAsync(manual, targets, actor.DisplayName, progress, ct);
        if (!run.IsSuccess)
        {
            var failed = await PersistAsync(manualId, targets, sources.Count, sources.Count, TranslationJobStatus.Unavailable,
                null, SafetyReport.Unavailable, [run.Message ?? "翻译不可用"], run.ErrorCode, actor, ct);
            return CommandResult<TranslationJobResult>.Rejected(run.ErrorCode!,
                $"{run.Message}（作业 {failed} 已记录为不可用，未产生译文文件）");
        }

        var missing = 0;
        var placeholderProblems = new List<string>();
        var samples = new List<TranslationSample>();
        foreach (var language in targets)
        {
            var map = run.Value!.ByLanguage.GetValueOrDefault(language)
                      ?? new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var source in sources)
            {
                if (!map.TryGetValue(source, out var target) || string.IsNullOrWhiteSpace(target))
                {
                    missing++;
                    continue;
                }
                foreach (var problem in PlaceholderGuard.Verify(source, target))
                    placeholderProblems.Add($"{language}：{Excerpt(source)} {problem}");
                samples.Add(new TranslationSample(language, source, target));
            }
        }

        // Glossary advice: a translation that ignores a term the source contains is a note for the reviewer, not a blocker.
        using (var check = factory.Create())
        {
            var terms = check.Terms.AsNoTracking().ToList();
            if (terms.Count > 0)
                foreach (var language in targets)
                {
                    var map = run.Value!.ByLanguage.GetValueOrDefault(language)
                              ?? new Dictionary<string, string>(StringComparer.Ordinal);
                    var pairs = sources.Where(map.ContainsKey).Select(source => (source, target: map[source]));
                    notes.AddRange(TermConflictDetector.Detect(terms, language, pairs)
                        .Select(conflict => $"术语冲突（{language}）{conflict}"));
                }
        }

        var checkedReport = await safety.CheckAsync(samples, ct);
        var report = checkedReport.IsSuccess ? checkedReport.Value! : SafetyReport.Unavailable;
        var evaluation = TranslationJobEvaluator.Evaluate(missing, placeholderProblems, report.Status);
        var output = evaluation.Status == TranslationJobStatus.Blocked ? null : SerializeOutput(run.Value!.ByLanguage);
        var outputHash = output is null ? null : CanonicalJson.HashJson(output);
        var jobId = await PersistAsync(manualId, targets, sources.Count, missing, evaluation.Status, output, report,
            evaluation.Reasons, null, actor, ct);
        return CommandResult<TranslationJobResult>.Ok(new TranslationJobResult(jobId, evaluation.Status, sources.Count,
            missing, evaluation.Reasons, report.Findings, outputHash, notes));
    }

    /// <summary>Recent jobs of one manual, newest first, for the translation page history.</summary>
    public async Task<IReadOnlyList<TranslationJobSummary>> ListAsync(int manualId, int take = 5,
        CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var rows = await db.TranslationJobs.AsNoTracking()
            .Where(job => job.ManualId == manualId)
            .OrderByDescending(job => job.CreatedAtUtc)
            .Take(Math.Clamp(take, 1, 50))
            .ToListAsync(ct);
        return rows.Select(row => new TranslationJobSummary(row.Id, row.Status,
            JsonSerializer.Deserialize<List<string>>(row.LanguagesJson, Json) ?? [],
            row.SegmentCount, row.MissingCount, row.OutputHash, row.CreatedAtUtc,
            JsonSerializer.Deserialize<List<string>>(row.ReasonsJson ?? "[]", Json) ?? [])).ToList();
    }

    private async Task<Guid> PersistAsync(int manualId, IReadOnlyList<string> languages, int segmentCount, int missing,
        TranslationJobStatus status, string? output, SafetyReport report, IReadOnlyList<string> reasons, string? errorCode,
        ActorContext actor, CancellationToken ct)
    {
        var row = new TranslationJobRow
        {
            Id = Guid.NewGuid(),
            ManualId = manualId,
            LanguagesJson = JsonSerializer.Serialize(languages, Json),
            Status = status.ToString(),
            SegmentCount = segmentCount,
            MissingCount = missing,
            OutputJson = output,
            OutputHash = output is null ? null : CanonicalJson.HashJson(output),
            SafetyJson = JsonSerializer.Serialize(report, Json),
            ReasonsJson = JsonSerializer.Serialize(reasons, Json),
            ErrorCode = errorCode,
            CreatedBy = actor.ActorId,
            CreatedAtUtc = DateTime.UtcNow,
            CompletedAtUtc = status is TranslationJobStatus.Completed or TranslationJobStatus.NeedsConfirmation
                ? DateTime.UtcNow
                : null,
        };
        await using var db = factory.Create();
        db.TranslationJobs.Add(row);
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    /// <summary>
    /// Canonical output: language keys and segment keys are sorted, so the same content always hashes the same no matter
    /// which order the translation memory happened to return it in.
    /// </summary>
    internal static string SerializeOutput(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> byLanguage) =>
        JsonSerializer.Serialize(
            byLanguage.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyDictionary<string, string>)pair.Value
                    .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal),
                StringComparer.Ordinal), Json);

    private static string Excerpt(string text) => text.Length <= 24 ? text : text[..24] + "…";
}
