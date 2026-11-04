using System.Text.Json;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Model;
using ManualStudio.Data.Automation;
using ManualStudio.Import.Automation;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Knowledge;

/// <summary>
/// Imports explanation candidates as review staging. Same source hash + parser version reuses the run without
/// re-parsing. A moved paragraph keeps its candidate and decision; a changed description supersedes the old
/// candidate; a removed referenced entry becomes a deprecation suggestion, never a hard delete.
/// </summary>
public sealed class KnowledgeImportService(DataContextFactory factory, SourceStore sources)
{
    public async Task<CommandResult<KnowledgeImportRun>> ImportAsync(Guid sourceRevisionId,
        KnowledgeImportOptions options, string expectedSourceHash, ActorContext actor, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var source = await (from rev in db.SourceRevisions.AsNoTracking()
                            join art in db.SourceArtifacts.AsNoTracking() on rev.SourceArtifactId equals art.Id
                            join blob in db.SourceBlobs.AsNoTracking() on rev.BlobHash equals blob.Hash
                            where rev.Id == sourceRevisionId
                            select new { rev, art, blob }).SingleOrDefaultAsync(ct);
        if (source is null)
            return CommandResult<KnowledgeImportRun>.Rejected(AutomationErrorCodes.NotFound, "找不到释义来源修订。");
        if (!string.Equals(source.rev.BlobHash, expectedSourceHash, StringComparison.OrdinalIgnoreCase))
            return CommandResult<KnowledgeImportRun>.Conflict(AutomationErrorCodes.SourceChanged, "来源哈希已变化，请重新读取。");
        var extension = Path.GetExtension(source.art.DisplayName).ToLowerInvariant();
        if (extension is not (".docx" or ".docm"))
            return CommandResult<KnowledgeImportRun>.Rejected(AutomationErrorCodes.SourceUnsupported, "释义来源必须是 .docx（或 .docm）。");

        var parserVersion = ExplanationParseResult.CurrentParserVersion;
        var existingRun = await db.KnowledgeImportRuns.AsNoTracking()
            .FirstOrDefaultAsync(r => r.SourceArtifactId == source.art.Id && r.SourceHash == source.rev.BlobHash
                && r.ParserVersion == parserVersion, ct);
        if (existingRun is not null)
            return CommandResult<KnowledgeImportRun>.Already(ToDto(existingRun, true));

        var path = sources.SafePath(source.blob.RelativePath);
        if (!File.Exists(path))
            return CommandResult<KnowledgeImportRun>.Permanent(AutomationErrorCodes.EvidenceMissing, "释义来源文件缺失。");

        LocatedDocument located;
        try
        {
            located = DocxLocatedReader.Read(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return CommandResult<KnowledgeImportRun>.Rejected(AutomationErrorCodes.SourceParseFailed, ex.Message);
        }
        // Options that the product cannot honour are refused, never reported as a successful no-op.
        if (options.ImportImages)
            return CommandResult<KnowledgeImportRun>.Rejected(AutomationErrorCodes.SourceUnsupported,
                "图片释义 OCR 尚未接通，ImportImages 选项不可用；请关闭该选项或先提供文字释义来源。");
        if (options.ClassifyWithAi)
            return CommandResult<KnowledgeImportRun>.Rejected(AutomationErrorCodes.ProviderCapabilityUnverified,
                "AI 分类尚未接通（没有可验证的模型能力），不能把确定性规则分类当成 AI 分类。");
        var parsed = ExplanationParser.Parse(located);
        var warnings = parsed.Warnings.ToList();
        var parsedGroups = parsed.Groups;
        if (options.MarkSoftwareScreensRestricted)
        {
            // Really excluded: a software-setting table is an operating instruction, not a button explanation.
            var excluded = parsedGroups.Count(g =>
                g.Candidates.Any(c => c.Classification == ExplanationClassification.TableInstruction));
            parsedGroups = parsedGroups.Where(g =>
                !g.Candidates.Any(c => c.Classification == ExplanationClassification.TableInstruction)).ToList();
            if (excluded > 0)
                warnings.Add($"已按设置把 {excluded} 个软件设置表分组排除在按钮释义库之外。");
        }

        var previousRun = await db.KnowledgeImportRuns.AsNoTracking()
            .Where(r => r.SourceArtifactId == source.art.Id && r.Id != Guid.Empty)
            .OrderByDescending(r => r.CreatedAtUtc).FirstOrDefaultAsync(ct);
        // Ownership is read from the located occurrences, not from the single ImportRunId: two sources that share a
        // definition share one candidate row, and "last import wins" would make the other source's disappearance check
        // silently skip it. Withdraw the occurrences of the revision this import supersedes, so a shared candidate
        // located in an older revision of this artifact is still found when the definition disappears.
        var previousCandidates = previousRun is null ? [] : await db.KnowledgeCandidates
            .Where(c => c.ImportRunId == previousRun.Id ||
                        c.LocationsJson.Contains(previousRun.SourceRevisionId.ToString("D"))).ToListAsync(ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var run = new KnowledgeImportRunRow
        {
            SourceArtifactId = source.art.Id,
            SourceRevisionId = source.rev.Id,
            SourceHash = source.rev.BlobHash,
            ParserVersion = parserVersion,
            Status = nameof(CandidateStatus.ReviewReady),
            WarningsJson = JsonSerializer.Serialize(warnings),
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.KnowledgeImportRuns.Add(run);

        var touchedGroups = new HashSet<Guid>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var newCount = 0;
        foreach (var groupResult in parsedGroups)
        {
            var groupKind = GroupKind(groupResult.Candidates[0].Classification);
            var group = await db.KnowledgeCandidateGroups
                .FirstOrDefaultAsync(g => g.GroupKind == groupKind && g.LabelKey == groupResult.LabelKey, ct);
            var templateJson = groupResult.SuggestedTemplate is null ? null : JsonSerializer.Serialize(groupResult.SuggestedTemplate);
            var riskJson = JsonSerializer.Serialize(groupResult.RiskCodes);
            var changed = false;
            if (group is null)
            {
                group = new KnowledgeCandidateGroupRow
                {
                    GroupKind = groupKind,
                    LabelKey = groupResult.LabelKey,
                    Classification = groupResult.Classification,
                    RiskCodesJson = riskJson,
                    SuggestedTemplateJson = templateJson,
                    HasBlockingConflict = groupResult.HasConflict,
                };
                db.KnowledgeCandidateGroups.Add(group);
                changed = true;
            }
            else if (group.Classification != groupResult.Classification || group.RiskCodesJson != riskJson
                     || group.SuggestedTemplateJson != templateJson || group.HasBlockingConflict != groupResult.HasConflict)
            {
                group.Classification = groupResult.Classification;
                group.RiskCodesJson = riskJson;
                group.SuggestedTemplateJson = templateJson;
                group.HasBlockingConflict = groupResult.HasConflict;
                group.UpdatedAtUtc = DateTime.UtcNow;
                changed = true;
            }

            foreach (var parsedCandidate in groupResult.Candidates)
            {
                seen.Add(parsedCandidate.Fingerprint);
                var locations = parsedCandidate.Locations.Select(l => new StoredLocation(
                    ToContractLocator(source.rev.Id, l.Locator), l.RawText, l.RawTextHash)).ToList();
                // Source text and position become evidence rows, so a published explanation can still be traced back.
                await EnsureEvidenceAsync(db, source.rev.Id, locations, ct);
                var primary = locations.Count > 0 ? JsonSerializer.Serialize(locations[0].Locator) : "{}";
                var existing = await db.KnowledgeCandidates
                    .FirstOrDefaultAsync(c => c.Fingerprint == parsedCandidate.Fingerprint, ct);
                if (existing is not null)
                {
                    var merged = MergeLocations(existing.LocationsJson, locations);
                    if (existing.LocationsJson != merged)
                    {
                        existing.LocationsJson = merged;
                        existing.PrimaryLocatorJson = primary;
                        existing.UpdatedAtUtc = DateTime.UtcNow;
                        changed = true;
                    }
                    existing.ImportRunId = run.Id;
                    if (existing.Status is nameof(CandidateStatus.Superseded) or nameof(CandidateStatus.DeprecatedSuggested))
                    {
                        existing.Status = nameof(CandidateStatus.ReviewReady);
                        changed = true;
                    }
                    continue;
                }

                var siblingVersions = await db.KnowledgeCandidates
                    .Where(c => c.GroupId == group.Id && c.ContextKey == parsedCandidate.ContextKey)
                    .Select(c => c.CandidateVersion).ToListAsync(ct);
                db.KnowledgeCandidates.Add(new KnowledgeCandidateRow
                {
                    GroupId = group.Id,
                    ImportRunId = run.Id,
                    Fingerprint = parsedCandidate.Fingerprint,
                    RawLabel = parsedCandidate.RawLabel ?? "",
                    LabelKey = parsedCandidate.LabelKey,
                    Description = parsedCandidate.Description,
                    DescriptionKey = parsedCandidate.DescriptionKey,
                    ContextKey = parsedCandidate.ContextKey,
                    ContextJson = parsedCandidate.ContextJson ?? "{}",
                    GroupHeading = parsedCandidate.GroupHeading,
                    ScreenTitle = parsedCandidate.ScreenTitle,
                    Classification = parsedCandidate.Classification.ToString(),
                    ElementKind = parsedCandidate.ElementKind.ToString(),
                    Origin = KnowledgeOrigin.AiCandidate.ToString(),
                    Status = nameof(CandidateStatus.ReviewReady),
                    CandidateVersion = (siblingVersions.Count == 0 ? 0 : siblingVersions.Max()) + 1,
                    PrimaryLocatorJson = primary,
                    LocationsJson = JsonSerializer.Serialize(locations),
                    RiskCodesJson = JsonSerializer.Serialize(parsedCandidate.RiskCodes),
                    TemplateProposalJson = parsedCandidate.TemplateProposal is null ? null : JsonSerializer.Serialize(parsedCandidate.TemplateProposal),
                });
                newCount++;
                changed = true;
            }

            if (changed)
            {
                group.GroupVersion++;
                group.UpdatedAtUtc = DateTime.UtcNow;
                touchedGroups.Add(group.Id);
            }
        }

        // Previously imported rows from this artifact that disappeared: keep decisions, mark the suggestion.
        if (previousRun is not null)
        {
            var decided = await db.KnowledgeCandidateDecisions.Select(d => d.CandidateId).Distinct().ToListAsync(ct);
            var decidedSet = decided.Where(id => id is not null).Select(id => id!.Value).ToHashSet();
            foreach (var old in previousCandidates.Where(c => !seen.Contains(c.Fingerprint)))
            {
                // Drop only this source's occurrence. A candidate that is still located in another source keeps its status
                // and its other evidence; marking it superseded would invalidate knowledge that is still present.
                // Withdraw the occurrences of the revision this import supersedes, not the new one: the previous run's
                // candidates are located in the old revision.
                var remaining = CandidateEvidence.RemoveRevision(old.LocationsJson, old.PrimaryLocatorJson,
                    previousRun.SourceRevisionId);
                old.LocationsJson = remaining.LocationsJson;
                old.PrimaryLocatorJson = remaining.PrimaryLocatorJson;
                if (remaining.RemainingLocations > 0)
                {
                    old.UpdatedAtUtc = DateTime.UtcNow;
                    continue;
                }
                old.Status = decidedSet.Contains(old.Id)
                    ? nameof(CandidateStatus.DeprecatedSuggested)
                    : nameof(CandidateStatus.Superseded);
                old.UpdatedAtUtc = DateTime.UtcNow;
                if (!touchedGroups.Contains(old.GroupId))
                {
                    var group = await db.KnowledgeCandidateGroups.SingleAsync(g => g.Id == old.GroupId, ct);
                    group.GroupVersion++;
                    group.UpdatedAtUtc = DateTime.UtcNow;
                    touchedGroups.Add(group.Id);
                }
            }
        }

        run.CandidateCount = parsedGroups.Sum(g => g.Candidates.Count);
        run.GroupCount = parsedGroups.Count;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return CommandResult<KnowledgeImportRun>.Ok(ToDto(run, false));
    }

    public async Task<CommandResult<ReviewGroupPage>> GetGroupsAsync(string? filterJson, string? cursor, int pageSize,
        CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 1, 200);
        await using var db = factory.Create();
        var groups = await db.KnowledgeCandidateGroups.AsNoTracking()
            .OrderBy(g => g.GroupKind).ThenBy(g => g.LabelKey).ToListAsync(ct);
        if (!string.IsNullOrWhiteSpace(filterJson))
        {
            try
            {
                using var filter = JsonDocument.Parse(filterJson);
                if (filter.RootElement.TryGetProperty("classification", out var classification))
                    groups = groups.Where(g => g.Classification == classification.GetString()).ToList();
                if (filter.RootElement.TryGetProperty("status", out var status))
                {
                    var statuses = await db.KnowledgeCandidates.AsNoTracking()
                        .Where(c => c.Status == status.GetString()).Select(c => c.GroupId).Distinct().ToListAsync(ct);
                    groups = groups.Where(g => statuses.Contains(g.Id)).ToList();
                }
                // The review table must be scoped to the source being reviewed, not to every import ever made.
                if (filter.RootElement.TryGetProperty("sourceRevisionId", out var revisionFilter)
                    && Guid.TryParse(revisionFilter.GetString(), out var revisionId))
                {
                    var scoped = await db.KnowledgeCandidates.AsNoTracking()
                        .Where(c => db.KnowledgeImportRuns.Any(r => r.Id == c.ImportRunId && r.SourceRevisionId == revisionId))
                        .Select(c => c.GroupId).Distinct().ToListAsync(ct);
                    groups = groups.Where(g => scoped.Contains(g.Id)).ToList();
                }
                if (filter.RootElement.TryGetProperty("sourceArtifactId", out var artifactFilter)
                    && Guid.TryParse(artifactFilter.GetString(), out var artifactId))
                {
                    var scoped = await db.KnowledgeCandidates.AsNoTracking()
                        .Where(c => db.KnowledgeImportRuns.Any(r => r.Id == c.ImportRunId && r.SourceArtifactId == artifactId))
                        .Select(c => c.GroupId).Distinct().ToListAsync(ct);
                    groups = groups.Where(g => scoped.Contains(g.Id)).ToList();
                }
                if (filter.RootElement.TryGetProperty("groupKind", out var kindFilter))
                    groups = groups.Where(g => g.GroupKind == kindFilter.GetString()).ToList();
            }
            catch (JsonException)
            {
                return CommandResult<ReviewGroupPage>.Rejected(AutomationErrorCodes.SourceInvalid, "筛选条件不是有效 JSON。");
            }
        }
        var skip = 0;
        if (!string.IsNullOrWhiteSpace(cursor) && int.TryParse(cursor, out var parsedSkip)) skip = Math.Max(0, parsedSkip);
        var page = groups.Skip(skip).Take(pageSize).ToList();
        var candidateRows = await db.KnowledgeCandidates.AsNoTracking()
            .Where(c => page.Select(g => g.Id).Contains(c.GroupId))
            .OrderBy(c => c.CreatedAtUtc).ToListAsync(ct);
        var dtos = page.Select(g => new KnowledgeConflictGroupDto(
            g.Id, g.LabelKey, g.Classification,
            candidateRows.Where(c => c.GroupId == g.Id).Select(ToDto).ToList(),
            JsonSerializer.Deserialize<IReadOnlyList<string>>(g.RiskCodesJson) ?? [],
            g.SuggestedTemplateJson, g.GroupVersion, g.HasBlockingConflict, g.GroupKind)).ToList();
        var next = skip + pageSize < groups.Count ? (skip + pageSize).ToString() : null;
        return CommandResult<ReviewGroupPage>.Ok(new ReviewGroupPage(dtos, next, groups.Count));
    }

    public async Task<CommandResult<IReadOnlyList<KnowledgeCandidateDecisionDto>>> SubmitDecisionsAsync(
        IReadOnlyList<KnowledgeDecisionRequest> decisions, ActorContext actor, CancellationToken ct = default)
    {
        if (decisions.Count == 0)
            return CommandResult<IReadOnlyList<KnowledgeCandidateDecisionDto>>.Rejected(AutomationErrorCodes.SourceInvalid, "没有审核决定。");
        await using var db = factory.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var groups = await db.KnowledgeCandidateGroups.Where(g => decisions.Select(d => d.GroupId).Contains(g.Id)).ToListAsync(ct);
        foreach (var decision in decisions)
        {
            var group = groups.FirstOrDefault(g => g.Id == decision.GroupId);
            if (group is null)
                return CommandResult<IReadOnlyList<KnowledgeCandidateDecisionDto>>.Rejected(AutomationErrorCodes.NotFound, "找不到候选分组。");
            if (group.GroupVersion != decision.ExpectedVersion)
                return CommandResult<IReadOnlyList<KnowledgeCandidateDecisionDto>>.Conflict(
                    AutomationErrorCodes.KnowledgeStale, "候选分组已变化，请刷新后重新审核。", group.GroupVersion);
            if (decision.Action is KnowledgeDecisionAction.ApproveVariant or KnowledgeDecisionAction.ApproveTemplate
                && group.HasBlockingConflict && (decision.CandidateIds is null || decision.CandidateIds.Count == 0))
                return CommandResult<IReadOnlyList<KnowledgeCandidateDecisionDto>>.Rejected(
                    AutomationErrorCodes.KnowledgeAmbiguous, "该分组存在同级冲突，必须逐项选择，不能整组批准。");
        }

        var results = new List<KnowledgeCandidateDecisionRow>();
        foreach (var decision in decisions)
        {
            var requested = decision.CandidateIds?.Distinct().ToList() ?? [];
            if (requested.Count > 1)
                return CommandResult<IReadOnlyList<KnowledgeCandidateDecisionDto>>.Rejected(
                    AutomationErrorCodes.SourceInvalid,
                    "每个决定只能针对一个候选条目；多项请分别提交，否则其余候选会被静默丢弃。");
            if (decision.Action is KnowledgeDecisionAction.SplitVariants or KnowledgeDecisionAction.MergeEquivalent)
                return CommandResult<IReadOnlyList<KnowledgeCandidateDecisionDto>>.Rejected(
                    AutomationErrorCodes.SourceInvalid, "拆分变体与合并等价说明尚未实现，不能记录该决定。");
            var candidateId = requested.Count == 1 ? requested[0] : (Guid?)null;
            if (candidateId is Guid id)
            {
                var candidate = await db.KnowledgeCandidates.SingleOrDefaultAsync(c => c.Id == id && c.GroupId == decision.GroupId, ct);
                if (candidate is null)
                    return CommandResult<IReadOnlyList<KnowledgeCandidateDecisionDto>>.Rejected(AutomationErrorCodes.NotFound, "找不到候选条目。");
                candidate.Status = decision.Action switch
                {
                    KnowledgeDecisionAction.Reject => nameof(CandidateStatus.Rejected),
                    KnowledgeDecisionAction.Defer => nameof(CandidateStatus.Deferred),
                    KnowledgeDecisionAction.Deprecate => nameof(CandidateStatus.DeprecatedSuggested),
                    _ => nameof(CandidateStatus.Accepted),
                };
                candidate.UpdatedAtUtc = DateTime.UtcNow;
            }
            var row = new KnowledgeCandidateDecisionRow
            {
                CandidateGroupId = decision.GroupId,
                CandidateId = candidateId,
                ExpectedCandidateVersion = decision.ExpectedVersion,
                Action = decision.Action.ToString(),
                ApprovedValue = decision.ApprovedValue,
                ApprovedPayloadHash = decision.ApprovedValue is null ? null : ByteHash.Sha256Hex(decision.ApprovedValue),
                ScopeJson = decision.ScopeJson,
                Reason = decision.Reason,
                EvidenceManifestHash = null,
                ActorIdentity = actor.ActorId,
                ActorDisplayName = actor.DisplayName,
                Origin = actor.Kind == ActorKind.Human ? "UserReview" : "Workflow",
            };
            db.KnowledgeCandidateDecisions.Add(row);
            results.Add(row);
        }
        foreach (var group in groups)
        {
            group.GroupVersion++;
            group.UpdatedAtUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return CommandResult<IReadOnlyList<KnowledgeCandidateDecisionDto>>.Ok(results.Select(ToDto).ToList());
    }

    /// <summary>
    /// Persisted decisions for a later session: newest decision per candidate (or per group when no candidate was named).
    /// The review page publishes from these ids instead of an in-memory list that a restart loses.
    /// </summary>
    public async Task<CommandResult<KnowledgeDecisionPage>> GetDecisionsAsync(string? filterJson, string? cursor,
        int pageSize, CancellationToken ct = default)
    {
        pageSize = Math.Clamp(pageSize, 1, 200);
        await using var db = factory.Create();
        var rows = await db.KnowledgeCandidateDecisions.AsNoTracking()
            .OrderByDescending(d => d.CreatedAtUtc).ToListAsync(ct);
        var latest = rows.GroupBy(d => d.CandidateId is Guid id ? id.ToString("D") : "g:" + d.CandidateGroupId)
            .Select(g => g.First()).ToList();
        string? labelKey = null;
        Guid? groupId = null;
        Guid? sourceRevisionId = null;
        var publishableOnly = false;
        if (!string.IsNullOrWhiteSpace(filterJson))
        {
            try
            {
                using var filter = JsonDocument.Parse(filterJson);
                if (filter.RootElement.TryGetProperty("labelKey", out var label)) labelKey = label.GetString();
                if (filter.RootElement.TryGetProperty("groupId", out var group)
                    && Guid.TryParse(group.GetString(), out var wantedGroup)) groupId = wantedGroup;
                if (filter.RootElement.TryGetProperty("sourceRevisionId", out var revision)
                    && Guid.TryParse(revision.GetString(), out var wantedRevision)) sourceRevisionId = wantedRevision;
                if (filter.RootElement.TryGetProperty("publishableOnly", out var publishable))
                    publishableOnly = publishable.ValueKind == JsonValueKind.True;
            }
            catch (JsonException)
            {
                return CommandResult<KnowledgeDecisionPage>.Rejected(AutomationErrorCodes.SourceInvalid,
                    "筛选条件不是有效 JSON。");
            }
        }
        var candidateIds = latest.Where(d => d.CandidateId is not null).Select(d => d.CandidateId!.Value)
            .Distinct().ToList();
        var candidates = await db.KnowledgeCandidates.AsNoTracking()
            .Where(c => candidateIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var groupIds = latest.Select(d => d.CandidateGroupId).Distinct().ToList();
        var groups = await db.KnowledgeCandidateGroups.AsNoTracking()
            .Where(g => groupIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, ct);
        Dictionary<Guid, KnowledgeImportRunRow>? runs = sourceRevisionId is null
            ? null
            : await db.KnowledgeImportRuns.AsNoTracking().ToDictionaryAsync(r => r.Id, ct);
        var decisions = new List<KnowledgeDecisionRecordDto>();
        foreach (var row in latest)
        {
            var action = Enum.TryParse<KnowledgeDecisionAction>(row.Action, out var parsed)
                ? parsed : KnowledgeDecisionAction.Defer;
            var candidate = row.CandidateId is Guid id && candidates.TryGetValue(id, out var found) ? found : null;
            var group = groups.GetValueOrDefault(row.CandidateGroupId);
            var dto = new KnowledgeDecisionRecordDto(row.Id, row.CandidateGroupId, row.CandidateId,
                candidate?.LabelKey ?? group?.LabelKey ?? "", candidate?.RawLabel, candidate?.Description, action,
                row.ApprovedValue, row.ScopeJson,
                candidate is not null && Enum.TryParse<CandidateStatus>(candidate.Status, out var status)
                    ? status : CandidateStatus.ReviewReady,
                row.ActorDisplayName, row.CreatedAtUtc);
            // A decision re-read for one source must not drag in another task's items; a shared candidate counts as owned
            // when any of its locations belongs to the scoped revision.
            if (sourceRevisionId is Guid scopedRevision)
            {
                var owned = candidate is not null
                    && ((runs is not null && runs.TryGetValue(candidate.ImportRunId, out var run)
                         && run.SourceRevisionId == scopedRevision)
                        || CandidateEvidence.TouchesRevision(candidate.LocationsJson, scopedRevision));
                if (!owned) continue;
            }
            if (labelKey is not null && !string.Equals(dto.LabelKey, labelKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (groupId is Guid wanted && dto.GroupId != wanted) continue;
            if (publishableOnly && !dto.Publishable) continue;
            decisions.Add(dto);
        }
        var skip = 0;
        if (!string.IsNullOrWhiteSpace(cursor) && int.TryParse(cursor, out var parsedSkip)) skip = Math.Max(0, parsedSkip);
        var page = decisions.Skip(skip).Take(pageSize).ToList();
        var next = skip + pageSize < decisions.Count ? (skip + pageSize).ToString() : null;
        return CommandResult<KnowledgeDecisionPage>.Ok(new KnowledgeDecisionPage(page, next, decisions.Count));
    }

    private static async Task EnsureEvidenceAsync(ManualStudioDbContext db, Guid revisionId,
        IReadOnlyList<StoredLocation> locations, CancellationToken ct)
    {
        foreach (var location in locations)
        {
            var id = CandidateEvidence.EvidenceId(CandidateEvidence.Key(location.Locator));
            if (await db.EvidenceItems.AnyAsync(e => e.Id == id, ct)) continue;
            db.EvidenceItems.Add(new EvidenceItemRow
            {
                Id = id, SourceRevisionId = revisionId,
                AnalysisVersion = ExplanationParseResult.CurrentParserVersion,
                LocatorJson = JsonSerializer.Serialize(location.Locator), RawTextHash = location.RawTextHash,
                Excerpt = location.RawText.Length > 500 ? location.RawText[..500] : location.RawText,
                ExtractionMethod = "docx-located", ExtractionVersion = DocxLocatedReader.ParserVersion,
                FactKind = "LabelExplanation", VerificationState = "Unverified",
            });
        }
    }

    private static KnowledgeImportRun ToDto(KnowledgeImportRunRow run, bool reused) => new(
        run.Id, run.SourceRevisionId, Enum.TryParse<CandidateStatus>(run.Status, out var s) ? s : CandidateStatus.Parsed,
        run.CandidateCount, run.GroupCount, reused || run.ReusedExisting,
        JsonSerializer.Deserialize<IReadOnlyList<string>>(run.WarningsJson) ?? []);

    private static KnowledgeCandidateDecisionDto ToDto(KnowledgeCandidateDecisionRow row) => new(
        row.Id, row.CandidateGroupId, row.ExpectedCandidateVersion,
        Enum.TryParse<KnowledgeDecisionAction>(row.Action, out var action) ? action : KnowledgeDecisionAction.Defer,
        row.ApprovedPayloadHash, row.EvidenceManifestHash, row.ActorIdentity,
        Enum.TryParse<KnowledgeOrigin>(row.Origin, out var origin) ? origin : KnowledgeOrigin.HumanEdit, row.CreatedAtUtc);

    private static KnowledgeCandidateDto ToDto(KnowledgeCandidateRow row)
    {
        var locations = JsonSerializer.Deserialize<List<StoredLocation>>(row.LocationsJson) ?? [];
        var evidence = CandidateEvidence.Items(row.LocationsJson);
        return new KnowledgeCandidateDto(row.Id, row.GroupId, row.RawLabel, row.LabelKey, row.Description,
            row.GroupHeading, row.ContextJson, evidence.Select(e => e.Id).ToList(), row.PrimaryLocatorJson,
            Enum.TryParse<CandidateStatus>(row.Status, out var status) ? status : CandidateStatus.ReviewReady,
            Enum.TryParse<KnowledgeOrigin>(row.Origin, out var origin) ? origin : KnowledgeOrigin.AiCandidate,
            row.CandidateVersion, locations.Select(l => l.Locator).ToList(), row.Classification,
            Enum.TryParse<ElementKind>(row.ElementKind, out var kind) ? kind : ElementKind.Button,
            JsonSerializer.Deserialize<IReadOnlyList<string>>(row.RiskCodesJson) ?? [],
            row.TemplateProposalJson,
            evidence.Select(e => e.Excerpt ?? "").Where(t => t.Length > 0).ToList());
    }

    private static string GroupKind(ExplanationClassification classification) => classification switch
    {
        ExplanationClassification.LabelDescription or ExplanationClassification.SameLabelVariants => "label",
        ExplanationClassification.MissingLabelDescription => "missing",
        ExplanationClassification.GroupHeading => "heading",
        ExplanationClassification.NavigationMultilingual => "navigation",
        ExplanationClassification.TableInstruction => "table",
        ExplanationClassification.ImageAdjacency => "image",
        _ => "narrative",
    };

    private static SourceLocator ToContractLocator(Guid revisionId, LocatedLocator locator) => new(
        revisionId, locator.PartUri, locator.BodyBlockIndex, locator.ParagraphIndex, locator.TableIndex,
        locator.RowIndex, locator.CellIndex, locator.RelationshipId, locator.ImagePartUri, locator.ImageHash,
        locator.ImageOccurrenceOrdinal, locator.RawTextHash, locator.VerifiedPageNumber);

    private static string MergeLocations(string existingJson, IReadOnlyList<StoredLocation> incoming)
    {
        var existing = JsonSerializer.Deserialize<List<StoredLocation>>(existingJson) ?? [];
        var keys = existing.Select(LocationKey).ToHashSet(StringComparer.Ordinal);
        existing.AddRange(incoming.Where(l => keys.Add(LocationKey(l))));
        return JsonSerializer.Serialize(existing);
    }

    private static string LocationKey(StoredLocation location)
    {
        var l = location.Locator;
        // The source revision is part of the identity: identical document structure in two sources (or two revisions)
        // are separate occurrences, otherwise the second source's evidence would be deduplicated away.
        return $"{l.SourceRevisionId}|{l.PartUri}|{l.BodyBlockIndex}|{l.ParagraphIndex}|{l.TableIndex}|{l.RowIndex}|{l.CellIndex}|" +
               $"{l.ImageHash}|{l.ImageOccurrenceOrdinal}|{location.RawTextHash}";
    }
}

/// <summary>One located occurrence of an explanation in the source document, with the exact bytes that were read.</summary>
internal sealed record StoredLocation(SourceLocator Locator, string RawText, string RawTextHash);

/// <summary>
/// Deterministic evidence identity for a located explanation: the same location in the same revision always yields the
/// same evidence id, so a candidate decision, the published revision and the element binding can all be traced to the
/// source text without another join table.
/// </summary>
internal static class CandidateEvidence
{
    private static readonly JsonSerializerOptions Stored = new(JsonSerializerDefaults.Web);

    public static string Key(SourceLocator locator) => string.Join('|', locator.SourceRevisionId, locator.PartUri,
        locator.BodyBlockIndex, locator.ParagraphIndex, locator.TableIndex, locator.RowIndex, locator.CellIndex,
        locator.ImageHash, locator.ImageOccurrenceOrdinal, locator.RawTextHash);

    public static Guid EvidenceId(string key) =>
        new(System.Security.Cryptography.SHA256
            .HashData(System.Text.Encoding.UTF8.GetBytes("knowledge-evidence:" + key)).AsSpan(0, 16));

    public static IReadOnlyList<(Guid Id, string? Excerpt)> Items(string locationsJson)
    {
        var items = new List<(Guid, string?)>();
        try
        {
            var locations = JsonSerializer.Deserialize<List<StoredLocation>>(locationsJson, Stored) ?? [];
            foreach (var location in locations)
                items.Add((EvidenceId(Key(location.Locator)), location.RawText));
        }
        catch (JsonException)
        {
            // A malformed location list yields no evidence rather than a made-up identity.
        }
        return items;
    }

    public static IReadOnlyList<Guid> Ids(string locationsJson) => Items(locationsJson).Select(i => i.Id).ToList();

    /// <summary>True when this candidate was located in the given source revision (shared candidates can have several).</summary>
    public static bool TouchesRevision(string locationsJson, Guid revisionId)
    {
        try
        {
            var locations = JsonSerializer.Deserialize<List<StoredLocation>>(locationsJson, Stored) ?? [];
            return locations.Any(location => location.Locator.SourceRevisionId == revisionId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Withdraws one source's occurrences and keeps the rest. A shared definition that is still present in another source
    /// stays valid instead of being marked superseded for the whole library.
    /// </summary>
    public static (string LocationsJson, string PrimaryLocatorJson, int RemainingLocations) RemoveRevision(
        string locationsJson, string primaryLocatorJson, Guid revisionId)
    {
        List<StoredLocation> locations;
        try
        {
            locations = JsonSerializer.Deserialize<List<StoredLocation>>(locationsJson, Stored) ?? [];
        }
        catch (JsonException)
        {
            return (locationsJson, primaryLocatorJson, 0);
        }
        var remaining = locations.Where(location => location.Locator.SourceRevisionId != revisionId).ToList();
        if (remaining.Count == locations.Count) return (locationsJson, primaryLocatorJson, locations.Count);
        var primary = remaining.Count > 0 ? JsonSerializer.Serialize(remaining[0].Locator) : "{}";
        return (JsonSerializer.Serialize(remaining), primary, remaining.Count);
    }
}
