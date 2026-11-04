using System.Text.Json;
using System.Text.Json.Nodes;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Core.Model;
using ManualStudio.Data.Automation;
using ManualStudio.Language;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Knowledge;

public sealed class ProposedReleaseManifest
{
    public int SchemaVersion { get; set; } = 1;
    public Guid? ExpectedActiveReleaseId { get; set; }
    public List<ProposedReleaseEntryManifest> Entries { get; set; } = [];
}

public sealed class ProposedReleaseEntryManifest
{
    public Guid EntryId { get; set; }
    public Guid RevisionId { get; set; }
    public int RevisionNo { get; set; }
    public string Kind { get; set; } = "Label";
    public string RawLabel { get; set; } = "";
    public string LabelKey { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
    public string Description { get; set; } = "";
    public string ElementKind { get; set; } = "Button";
    public string Language { get; set; } = "zh-TW";
    public string ScopeOwnerKey { get; set; } = "builtin";
    public string? ContextRuleJson { get; set; }
    public string? ParametersJson { get; set; }
    public List<Guid> EvidenceIds { get; set; } = [];
    public string ContentHash { get; set; } = "";
}

/// <summary>
/// Immutable knowledge releases with a separate KnowledgeReleaseApproval. Publishing is one transaction:
/// authority revisions, release list, active channel and the legacy LabelEntry/LabelPattern projection.
/// Candidate decisions or manual-review decisions cannot be used as a manual publication approval.
/// </summary>
public sealed class KnowledgeReleaseService(DataContextFactory factory, WorkflowBlobStore blobs,
    Func<Task>? faultInjector = null) : IKnowledgeCatalog
{
    private sealed record Proposed(ProposedReleaseEntryManifest Entry, string ContextIdentity);

    public async Task<CommandResult<KnowledgeReleaseDto>> GetActiveReleaseAsync(CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var channel = await db.KnowledgeChannels.AsNoTracking().FirstOrDefaultAsync(c => c.Name == "default", ct);
        if (channel?.ActiveReleaseId is not Guid id)
            return CommandResult<KnowledgeReleaseDto>.Rejected(AutomationErrorCodes.KnowledgeStale, "尚未发布知识版本。");
        var release = await db.KnowledgeReleases.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);
        return release is null
            ? CommandResult<KnowledgeReleaseDto>.Rejected(AutomationErrorCodes.KnowledgeStale, "活动知识版本缺失。")
            : CommandResult<KnowledgeReleaseDto>.Ok(ToDto(release));
    }

    public async Task<CommandResult<KnowledgeReleaseDto>> GetReleaseAsync(Guid releaseId, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var release = await db.KnowledgeReleases.AsNoTracking().SingleOrDefaultAsync(r => r.Id == releaseId, ct);
        return release is null
            ? CommandResult<KnowledgeReleaseDto>.Rejected(AutomationErrorCodes.NotFound, "找不到知识版本。")
            : CommandResult<KnowledgeReleaseDto>.Ok(ToDto(release));
    }

    public async Task<CommandResult<IReadOnlyList<KnowledgeEntryRevisionDto>>> GetRevisionsAsync(Guid releaseId,
        CancellationToken ct = default)
    {
        await using var db = factory.Create();
        if (!await db.KnowledgeReleases.AnyAsync(r => r.Id == releaseId, ct))
            return CommandResult<IReadOnlyList<KnowledgeEntryRevisionDto>>.Rejected(AutomationErrorCodes.NotFound, "找不到知识版本。");
        var revisions = await LoadRevisionsAsync(db, releaseId, ct);
        return CommandResult<IReadOnlyList<KnowledgeEntryRevisionDto>>.Ok(revisions);
    }

    /// <summary>
    /// Resolves within the release the caller pinned. A task's draft must never mix knowledge versions just because the
    /// global active release moved on; only a query without a pinned release falls back to the active one.
    /// </summary>
    public async Task<CommandResult<LabelResolution>> ResolveAsync(LabelQuery query, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var pinned = query.KnowledgeReleaseId == Guid.Empty ? (Guid?)null : query.KnowledgeReleaseId;
        Guid releaseId;
        if (pinned is Guid requested)
        {
            if (!await db.KnowledgeReleases.AnyAsync(r => r.Id == requested, ct))
                return CommandResult<LabelResolution>.Ok(
                    LabelResolution.Unavailable($"指定的知识版本不存在：{requested:D}；不能改用其他版本解析。"));
            releaseId = requested;
        }
        else
        {
            var channel = await db.KnowledgeChannels.AsNoTracking().FirstOrDefaultAsync(c => c.Name == "default", ct);
            if (channel?.ActiveReleaseId is not Guid active)
                return CommandResult<LabelResolution>.Ok(LabelResolution.Unavailable("没有已发布知识版本，无法解析释义。"));
            releaseId = active;
        }
        var revisions = await LoadRevisionsAsync(db, releaseId, ct);
        var resolution = KnowledgeResolver.Resolve(query with { KnowledgeReleaseId = releaseId }, revisions);
        if (resolution.EntryRevisionId is Guid entryRevisionId)
        {
            var evidence = await db.KnowledgeEvidenceBindings.AsNoTracking()
                .Where(b => b.EntryRevisionId == entryRevisionId).Select(b => b.EvidenceId).Distinct().ToListAsync(ct);
            if (evidence.Count > 0)
                resolution = resolution with { EvidenceIds = evidence };
        }
        return CommandResult<LabelResolution>.Ok(resolution);
    }

    /// <summary>
    /// Legacy labels/patterns become visibly unreviewed revisions in a LegacyImported release. No approval,
    /// reviewer, scope or context is fabricated when the old rows do not contain it.
    /// </summary>
    public async Task<CommandResult<KnowledgeReleaseDto>> ImportLegacyAsync(ActorContext actor, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var channel = await db.KnowledgeChannels.SingleOrDefaultAsync(c => c.Name == "default", ct);
        if (channel?.ActiveReleaseId is not null)
        {
            var active = await db.KnowledgeReleases.AsNoTracking().SingleAsync(r => r.Id == channel.ActiveReleaseId, ct);
            return CommandResult<KnowledgeReleaseDto>.Already(ToDto(active));
        }

        var labels = await db.LabelEntries.AsNoTracking().OrderBy(l => l.Id).ToListAsync(ct);
        var patterns = await db.LabelPatterns.AsNoTracking().OrderBy(p => p.Id).ToListAsync(ct);
        if (labels.Count == 0 && patterns.Count == 0)
            return CommandResult<KnowledgeReleaseDto>.Rejected(AutomationErrorCodes.NotFound, "没有可迁移的旧释义。");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var manifest = new ProposedReleaseManifest();
        var release = new KnowledgeReleaseRow
        {
            Version = 1, Status = nameof(KnowledgeReleaseStatus.LegacyImported),
            PublishedBy = null, PublishedAtUtc = null, ApprovalId = null,
        };
        db.KnowledgeReleases.Add(release);
        foreach (var label in labels)
        {
            var scope = ScopeOf(label.Scope, label.SeriesId, label.MachineId);
            if (scope is null) continue;
            var entry = new KnowledgeEntryRow { Kind = "Label", LegacyLabelEntryId = label.Id };
            var parameters = label.History.Count == 0 ? null : JsonSerializer.Serialize(new { legacyHistory = label.History });
            var revision = new KnowledgeEntryRevisionRow
            {
                EntryId = entry.Id, RevisionNo = 1, RawLabel = label.Label,
                LabelKey = TextMatching.Normalize(label.Label), AliasesJson = JsonSerializer.Serialize(label.Aliases),
                Description = label.Description, ElementKind = label.Kind.ToString(), Language = "zh-TW",
                ScopeOwnerKey = scope, ContextRuleJson = null, ParametersJson = parameters,
                Origin = KnowledgeOrigin.LegacyImport.ToString(),
                VerificationState = KnowledgeVerificationState.UnreviewedLegacy.ToString(),
            };
            revision.ContentHash = ContentHash("Label", revision.RawLabel, revision.LabelKey, label.Aliases,
                revision.Description, revision.ElementKind, revision.Language, revision.ScopeOwnerKey,
                revision.ContextRuleJson, revision.ParametersJson);
            db.KnowledgeEntries.Add(entry);
            db.KnowledgeEntryRevisions.Add(revision);
            db.KnowledgeReleaseEntries.Add(new KnowledgeReleaseEntryRow
            {
                ReleaseId = release.Id, EntryId = entry.Id, EntryRevisionId = revision.Id,
            });
            manifest.Entries.Add(new ProposedReleaseEntryManifest
            {
                EntryId = entry.Id, RevisionId = revision.Id, RevisionNo = 1, Kind = "Label",
                RawLabel = revision.RawLabel, LabelKey = revision.LabelKey, Aliases = label.Aliases,
                Description = revision.Description, ElementKind = revision.ElementKind, Language = revision.Language,
                ScopeOwnerKey = revision.ScopeOwnerKey, ContextRuleJson = null, ParametersJson = parameters,
                ContentHash = revision.ContentHash,
            });
        }
        foreach (var pattern in patterns)
        {
            var entry = new KnowledgeEntryRow { Kind = "Pattern", LegacyPatternId = pattern.Id };
            var parameters = JsonSerializer.Serialize(new { regex = pattern.Regex, template = pattern.Template, priority = pattern.Priority });
            var revision = new KnowledgeEntryRevisionRow
            {
                EntryId = entry.Id, RevisionNo = 1, RawLabel = pattern.Regex,
                LabelKey = TextMatching.Normalize(pattern.Regex), AliasesJson = "[]",
                Description = pattern.Template, ElementKind = pattern.Kind.ToString(), Language = "zh-TW",
                ScopeOwnerKey = KnowledgeScopeKey.Builtin, ContextRuleJson = null, ParametersJson = parameters,
                Origin = KnowledgeOrigin.LegacyImport.ToString(),
                VerificationState = KnowledgeVerificationState.UnreviewedLegacy.ToString(),
            };
            revision.ContentHash = ContentHash("Pattern", revision.RawLabel, revision.LabelKey, [],
                revision.Description, revision.ElementKind, revision.Language, revision.ScopeOwnerKey,
                revision.ContextRuleJson, revision.ParametersJson);
            db.KnowledgeEntries.Add(entry);
            db.KnowledgeEntryRevisions.Add(revision);
            db.KnowledgeReleaseEntries.Add(new KnowledgeReleaseEntryRow
            {
                ReleaseId = release.Id, EntryId = entry.Id, EntryRevisionId = revision.Id,
            });
            manifest.Entries.Add(new ProposedReleaseEntryManifest
            {
                EntryId = entry.Id, RevisionId = revision.Id, RevisionNo = 1, Kind = "Pattern",
                RawLabel = revision.RawLabel, LabelKey = revision.LabelKey, Aliases = [],
                Description = revision.Description, ElementKind = revision.ElementKind, Language = revision.Language,
                ScopeOwnerKey = revision.ScopeOwnerKey, ContextRuleJson = null, ParametersJson = parameters,
                ContentHash = revision.ContentHash,
            });
        }
        release.ManifestHash = CanonicalJson.Hash(manifest);
        var blobHash = await blobs.PutJsonAsync("knowledge", JsonSerializer.Serialize(manifest), ct);
        if (channel is null) db.KnowledgeChannels.Add(new KnowledgeChannelRow { Name = "default", ActiveReleaseId = release.Id });
        else { channel.ActiveReleaseId = release.Id; channel.RowVersion++; }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        _ = blobHash;
        return CommandResult<KnowledgeReleaseDto>.Ok(ToDto(release));
    }

    public async Task<CommandResult<KnowledgeReleasePreviewDto>> PrepareReleaseAsync(
        IReadOnlyList<Guid> decisionIds, Guid? expectedActiveReleaseId, ActorContext actor, CancellationToken ct = default)
    {
        if (decisionIds.Count == 0)
            return PreviewFail(AutomationErrorCodes.SourceInvalid, "没有选择候选决定。");
        await using var db = factory.Create();
        var decisions = await db.KnowledgeCandidateDecisions.AsNoTracking()
            .Where(d => decisionIds.Contains(d.Id)).OrderBy(d => d.CreatedAtUtc).ToListAsync(ct);
        if (decisions.Count != decisionIds.Distinct().Count())
            return PreviewFail(AutomationErrorCodes.NotFound, "部分候选决定不存在。");
        var candidateIds = decisions.Where(d => d.CandidateId is not null).Select(d => d.CandidateId!.Value).Distinct().ToList();
        var candidates = await db.KnowledgeCandidates.AsNoTracking()
            .Where(c => candidateIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var candidateGroups = await db.KnowledgeCandidateGroups.AsNoTracking().ToDictionaryAsync(g => g.Id, ct);
        var channel = await db.KnowledgeChannels.AsNoTracking().FirstOrDefaultAsync(c => c.Name == "default", ct);
        var activeId = channel?.ActiveReleaseId;
        if (expectedActiveReleaseId != activeId)
            return PreviewFail(AutomationErrorCodes.KnowledgeStale, "活动知识版本已变化，请刷新后重试。");

        var existingRevisions = await db.KnowledgeEntryRevisions.AsNoTracking().ToListAsync(ct);
        var entries = await db.KnowledgeEntries.AsNoTracking().ToDictionaryAsync(e => e.Id, ct);
        var activeRevisions = activeId is Guid activeReleaseId
            ? await LoadRevisionsAsync(db, activeReleaseId, ct) : [];
        var proposed = new List<Proposed>();
        var newEntryIds = new HashSet<Guid>();
        var removedEntryIds = new HashSet<Guid>();
        foreach (var decision in decisions)
        {
            var action = Enum.Parse<KnowledgeDecisionAction>(decision.Action);
            if (action is KnowledgeDecisionAction.Reject or KnowledgeDecisionAction.Defer) continue;
            if (decision.CandidateId is not Guid candidateId)
                return PreviewFail(AutomationErrorCodes.KnowledgeMissingContext, "候选决定缺少候选条目。");
            if (!candidates.TryGetValue(candidateId, out var candidate))
                return PreviewFail(AutomationErrorCodes.NotFound, "候选条目不存在。");
            var (scopeOwner, contextJson) = ParseScope(decision.ScopeJson);
            if (!KnowledgeScopeKey.IsValid(scopeOwner))
                return PreviewFail(AutomationErrorCodes.KnowledgeMissingContext, "知识范围必须是 builtin、series:<id> 或 machine:<id>。");
            var contextIdentity = contextJson is null ? "" : CanonicalJson.HashJson(contextJson);
            // A candidate that carries source conditions (机构/画面/方向等) must publish with some applicability rule:
            // a decision that drops all of them would turn a scoped item into a generic one and auto-apply across scopes.
            // Alias/link/deprecate decisions target existing entries instead of publishing this candidate's content.
            if (contextJson is null && action is KnowledgeDecisionAction.ApproveVariant or KnowledgeDecisionAction.ApproveTemplate
                && CandidateHasSourceConditions(candidate.ContextJson))
                return PreviewFail(AutomationErrorCodes.KnowledgeMissingContext,
                    $"候选「{candidate.RawLabel}」带有来源适用条件；决定必须保留适用条件，不能发布为通用说明。");
            var candidateStatus = Enum.TryParse<CandidateStatus>(candidate.Status, out var currentStatus)
                ? currentStatus : CandidateStatus.ReviewReady;
            if (action == KnowledgeDecisionAction.Deprecate)
            {
                // Deprecation is an explicit removal from the next release; it is never implied by rejecting a candidate.
                var target = FindEntry(existingRevisions, entries, candidate.LabelKey, scopeOwner, contextIdentity, "Label", null);
                if (target is null)
                    return PreviewFail(AutomationErrorCodes.NotFound, "Deprecate 找不到要停用的知识条目。");
                removedEntryIds.Add(target.EntryId);
                continue;
            }
            if (action is KnowledgeDecisionAction.SplitVariants or KnowledgeDecisionAction.MergeEquivalent)
                return PreviewFail(AutomationErrorCodes.SourceInvalid, "拆分歧义变体与合并等价说明尚未实现，不能用该决定发布知识。");
            if (candidateStatus is CandidateStatus.Superseded or CandidateStatus.Rejected
                or CandidateStatus.DeprecatedSuggested)
                return PreviewFail(AutomationErrorCodes.KnowledgeStale,
                    $"候选「{candidate.RawLabel}」已失效（{candidateStatus}）；请对当前候选重新审核后再发布。");
            var kind = action == KnowledgeDecisionAction.ApproveTemplate ? "Pattern" : "Label";
            var description = action == KnowledgeDecisionAction.ApproveTemplate
                ? candidate.Description
                : string.IsNullOrWhiteSpace(decision.ApprovedValue) ? candidate.Description : decision.ApprovedValue;
            string? parameters = null;
            if (kind == "Pattern")
            {
                var templateJson = candidate.TemplateProposalJson
                    ?? candidateGroups.GetValueOrDefault(candidate.GroupId)?.SuggestedTemplateJson;
                if (templateJson is null)
                    return PreviewFail(AutomationErrorCodes.ModelInvalidReference, "模板候选缺少模板内容。");
                using var proposal = JsonDocument.Parse(templateJson);
                if (!proposal.RootElement.TryGetProperty("BackfillVerified", out var verified) || !verified.GetBoolean())
                    return PreviewFail(AutomationErrorCodes.KnowledgeMissingContext, "模板未通过样例回填验证，不能发布。");
                parameters = JsonSerializer.Serialize(new
                {
                    regex = proposal.RootElement.GetProperty("Regex").GetString(),
                    template = proposal.RootElement.GetProperty("Template").GetString(),
                });
                description = proposal.RootElement.GetProperty("Template").GetString() ?? "";
            }

            var existing = FindEntry(existingRevisions, entries, candidate.LabelKey, scopeOwner, contextIdentity, kind, parameters);
            var aliases = existing is null ? new List<string>() : existing.Aliases.ToList();
            if (action == KnowledgeDecisionAction.AddAlias)
            {
                if (existing is null)
                    return PreviewFail(AutomationErrorCodes.NotFound, "AddAlias 需要已存在的知识条目。");
                var alias = decision.ApprovedValue?.Trim();
                if (string.IsNullOrWhiteSpace(alias))
                    return PreviewFail(AutomationErrorCodes.SourceInvalid, "AddAlias 需要明确的别名。");
                if (!aliases.Contains(alias, StringComparer.Ordinal)) aliases.Add(alias);
            }
            if (action == KnowledgeDecisionAction.LinkExisting)
            {
                if (existing is null)
                    return PreviewFail(AutomationErrorCodes.NotFound, "LinkExisting 找不到可链接的条目。");
                // Linking a source binds evidence to the approved revision; it must not rewrite the explanation or the
                // aliases. Changing text needs an explicit update decision.
                var bound = await BoundEvidenceIdsAsync(db, existing.RevisionId, ct);
                proposed.Add(new Proposed(new ProposedReleaseEntryManifest
                {
                    EntryId = existing.EntryId, RevisionId = existing.RevisionId, RevisionNo = existing.RevisionNo,
                    Kind = kind, RawLabel = existing.RawLabel, LabelKey = existing.LabelKey,
                    Aliases = [.. existing.Aliases], Description = existing.Description,
                    ElementKind = existing.ElementKind, Language = existing.Language,
                    ScopeOwnerKey = existing.ScopeOwnerKey, ContextRuleJson = existing.ContextRuleJson,
                    ParametersJson = existing.ParametersJson, ContentHash = existing.ContentHash,
                    EvidenceIds = [.. bound, .. CandidateEvidence.Ids(candidate.LocationsJson)],
                }, contextIdentity));
                continue;
            }

            var entryId = existing?.EntryId ?? Guid.NewGuid();
            var revisionNo = existing is null ? 1 :
                existingRevisions.Where(r => r.EntryId == entryId).Select(r => r.RevisionNo).DefaultIfEmpty(0).Max() + 1;
            var revisionId = Guid.NewGuid();
            var rawLabel = existing?.RawLabel ?? candidate.RawLabel;
            var labelKey = existing?.LabelKey ?? candidate.LabelKey;
            var contentHash = ContentHash(kind, rawLabel, labelKey, aliases, description,
                candidate.ElementKind.ToString(), "zh-TW", scopeOwner, contextJson, parameters);
            if (existing is not null && existing.ContentHash == contentHash)
            {
                revisionId = existing.RevisionId;
                revisionNo = existing.RevisionNo;
            }
            if (existing is null || existing.ContentHash != contentHash) newEntryIds.Add(entryId);
            proposed.Add(new Proposed(new ProposedReleaseEntryManifest
            {
                EntryId = entryId, RevisionId = revisionId, RevisionNo = revisionNo, Kind = kind,
                RawLabel = rawLabel, LabelKey = labelKey, Aliases = aliases, Description = description,
                ElementKind = candidate.ElementKind.ToString(), Language = "zh-TW", ScopeOwnerKey = scopeOwner,
                ContextRuleJson = contextJson, ParametersJson = parameters, ContentHash = contentHash,
                EvidenceIds = [.. CandidateEvidence.Ids(candidate.LocationsJson)],
            }, contextIdentity));
        }

        // A release is a delta on top of the previous one: entries this decision set does not touch stay published.
        foreach (var activeRevision in activeRevisions)
        {
            if (removedEntryIds.Contains(activeRevision.EntryId)) continue;
            if (proposed.Any(p => p.Entry.EntryId == activeRevision.EntryId)) continue;
            proposed.Add(new Proposed(new ProposedReleaseEntryManifest
            {
                EntryId = activeRevision.EntryId, RevisionId = activeRevision.Id, RevisionNo = activeRevision.RevisionNo,
                Kind = activeRevision.Kind.ToString(), RawLabel = activeRevision.RawLabel, LabelKey = activeRevision.LabelKey,
                Aliases = [.. activeRevision.Aliases], Description = activeRevision.Description,
                ElementKind = activeRevision.ElementKind.ToString(), Language = activeRevision.Language,
                ScopeOwnerKey = activeRevision.ScopeOwnerKey, ContextRuleJson = activeRevision.ContextRuleJson,
                ParametersJson = activeRevision.ParametersJson, ContentHash = activeRevision.ContentHash,
            }, ContextIdentity(activeRevision.ContextRuleJson)));
        }
        if (proposed.Count == 0)
            return PreviewFail(AutomationErrorCodes.ReviewBlocked, "选中的决定没有可发布的知识条目。");
        var conflict = ValidateProposal(proposed, activeRevisions, newEntryIds);
        if (conflict is not null) return PreviewFail(conflict.Value.Code, conflict.Value.Message);

        var decisionManifest = new
        {
            schemaVersion = 1,
            decisions = decisions.Select(d => new
            {
                id = d.Id, groupId = d.CandidateGroupId, candidateId = d.CandidateId, action = d.Action,
                approvedPayloadHash = d.ApprovedPayloadHash, actor = d.ActorIdentity, origin = d.Origin,
                evidenceManifestHash = d.CandidateId is Guid candidateIdForEvidence
                    && candidates.TryGetValue(candidateIdForEvidence, out var evidenceCandidate)
                        ? CanonicalJson.Hash(new { evidence = CandidateEvidence.Ids(evidenceCandidate.LocationsJson) })
                        : null,
                createdAtUtc = d.CreatedAtUtc,
            }).ToList(),
        };
        var decisionJson = JsonSerializer.Serialize(decisionManifest);
        var decisionHash = CanonicalJson.HashJson(decisionJson);
        var decisionBlob = await blobs.PutJsonAsync("knowledge", decisionJson, ct);

        var manifest = new ProposedReleaseManifest { ExpectedActiveReleaseId = activeId, Entries = proposed.Select(p => p.Entry).ToList() };
        var manifestJson = JsonSerializer.Serialize(manifest);
        var manifestHash = CanonicalJson.Hash(manifest);
        var manifestBlob = await blobs.PutJsonAsync("knowledge", manifestJson, ct);
        var previewHash = CanonicalJson.Hash(new
        {
            schemaVersion = 1, expectedActiveReleaseId = activeId, decisionHash, manifestHash,
        });
        var preview = new KnowledgeReleasePreviewRow
        {
            ExpectedActiveReleaseId = activeId,
            CandidateDecisionManifestBlobHash = decisionBlob,
            CandidateDecisionManifestHash = decisionHash,
            ProposedReleaseManifestBlobHash = manifestBlob,
            ProposedReleaseManifestHash = manifestHash,
            PreviewHash = previewHash,
            Status = "Prepared",
        };
        db.KnowledgeReleasePreviews.Add(preview);
        await db.SaveChangesAsync(ct);
        return CommandResult<KnowledgeReleasePreviewDto>.Ok(ToDto(preview));
    }

    public async Task<CommandResult<KnowledgeReleaseApprovalDto>> ApproveReleaseAsync(Guid previewId, string previewHash,
        string decisionManifestHash, Guid? expectedActiveReleaseId, ActorContext actor, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var preview = await db.KnowledgeReleasePreviews.SingleOrDefaultAsync(p => p.Id == previewId, ct);
        if (preview is null)
            return CommandResult<KnowledgeReleaseApprovalDto>.Rejected(AutomationErrorCodes.NotFound, "找不到知识发布预览。");
        if (preview.PreviewHash != previewHash || preview.CandidateDecisionManifestHash != decisionManifestHash
            || preview.ExpectedActiveReleaseId != expectedActiveReleaseId)
            return CommandResult<KnowledgeReleaseApprovalDto>.Conflict(AutomationErrorCodes.KnowledgeStale, "预览或决定清单哈希不一致。");
        var channel = await db.KnowledgeChannels.AsNoTracking().FirstOrDefaultAsync(c => c.Name == "default", ct);
        if ((channel?.ActiveReleaseId) != expectedActiveReleaseId)
            return CommandResult<KnowledgeReleaseApprovalDto>.Conflict(AutomationErrorCodes.KnowledgeStale, "活动知识版本已变化。");
        if (preview.Status != "Prepared")
            return CommandResult<KnowledgeReleaseApprovalDto>.Conflict(AutomationErrorCodes.ReviewConflict, "预览已批准或已失效。");
        if (actor.Kind != ActorKind.Human && actor.Kind != ActorKind.Migration)
            return CommandResult<KnowledgeReleaseApprovalDto>.Rejected(AutomationErrorCodes.Forbidden, "知识发布必须由真实用户审核批准。");
        var approval = new KnowledgeReleaseApprovalRow
        {
            PreviewId = preview.Id, PreviewHash = preview.PreviewHash,
            DecisionManifestHash = preview.CandidateDecisionManifestHash,
            ExpectedActiveReleaseId = expectedActiveReleaseId,
            ActorIdentity = actor.ActorId, Origin = KnowledgeOrigin.UserReview.ToString(),
        };
        db.KnowledgeReleaseApprovals.Add(approval);
        preview.Status = "Approved";
        preview.RowVersion++;
        await db.SaveChangesAsync(ct);
        return CommandResult<KnowledgeReleaseApprovalDto>.Ok(ToDto(approval));
    }

    public async Task<CommandResult<KnowledgeReleaseDto>> PublishReleaseAsync(Guid approvalId,
        Guid? expectedActiveReleaseId, ActorContext actor, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var approval = await db.KnowledgeReleaseApprovals.AsNoTracking().SingleOrDefaultAsync(a => a.Id == approvalId, ct);
        if (approval is null)
            return ReleaseFail(AutomationErrorCodes.NotFound, "找不到知识发布批准。");
        if (await db.KnowledgeApprovalRevocations.AnyAsync(r => r.ApprovalId == approvalId, ct))
            return ReleaseFail(AutomationErrorCodes.ReviewRevoked, "知识发布批准已被撤销。");
        var preview = await db.KnowledgeReleasePreviews.AsNoTracking().SingleOrDefaultAsync(p => p.Id == approval.PreviewId, ct);
        if (preview is null || preview.PreviewHash != approval.PreviewHash || preview.Status != "Approved")
            return ReleaseFail(AutomationErrorCodes.KnowledgeStale, "预览状态或哈希不一致。");
        if (approval.ExpectedActiveReleaseId != expectedActiveReleaseId)
            return ReleaseFail(AutomationErrorCodes.KnowledgeStale, "批准绑定的活动版本与请求不一致。");
        var manifestJson = await blobs.ReadJsonAsync("knowledge", preview.ProposedReleaseManifestBlobHash, ct);
        if (manifestJson is null) return ReleaseFail(AutomationErrorCodes.EvidenceMissing, "发布清单 blob 缺失。");
        var manifest = JsonSerializer.Deserialize<ProposedReleaseManifest>(manifestJson);
        if (manifest is null || CanonicalJson.Hash(manifest) != preview.ProposedReleaseManifestHash)
            return ReleaseFail(AutomationErrorCodes.EvidenceHashMismatch, "发布清单哈希不一致。");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var channel = await db.KnowledgeChannels.SingleOrDefaultAsync(c => c.Name == "default", ct);
        if ((channel?.ActiveReleaseId) != expectedActiveReleaseId)
            return ReleaseFail(AutomationErrorCodes.KnowledgeStale, "活动知识版本已被其他操作改变。");
        var nextVersion = (await db.KnowledgeReleases.MaxAsync(r => (int?)r.Version, ct) ?? 0) + 1;
        var release = new KnowledgeReleaseRow
        {
            Version = nextVersion, ParentReleaseId = expectedActiveReleaseId,
            ManifestHash = preview.ProposedReleaseManifestHash, Status = nameof(KnowledgeReleaseStatus.Published),
            ApprovalId = approval.Id, PublishedBy = actor.ActorId, PublishedAtUtc = DateTime.UtcNow,
        };
        db.KnowledgeReleases.Add(release);
        try
        {
            foreach (var item in manifest.Entries)
            {
                if (!await db.KnowledgeEntries.AnyAsync(e => e.Id == item.EntryId, ct))
                    db.KnowledgeEntries.Add(new KnowledgeEntryRow { Id = item.EntryId, Kind = item.Kind });
                if (!await db.KnowledgeEntryRevisions.AnyAsync(r => r.Id == item.RevisionId, ct))
                {
                    db.KnowledgeEntryRevisions.Add(new KnowledgeEntryRevisionRow
                    {
                        Id = item.RevisionId, EntryId = item.EntryId, RevisionNo = item.RevisionNo,
                        RawLabel = item.RawLabel, LabelKey = item.LabelKey, AliasesJson = JsonSerializer.Serialize(item.Aliases),
                        Description = item.Description, ElementKind = item.ElementKind, Language = item.Language,
                        ScopeOwnerKey = item.ScopeOwnerKey, ContextRuleJson = item.ContextRuleJson,
                        ParametersJson = item.ParametersJson, Origin = KnowledgeOrigin.CandidateReview.ToString(),
                        VerificationState = KnowledgeVerificationState.Approved.ToString(), ContentHash = item.ContentHash,
                    });
                }
                db.KnowledgeReleaseEntries.Add(new KnowledgeReleaseEntryRow
                {
                    ReleaseId = release.Id, EntryId = item.EntryId, EntryRevisionId = item.RevisionId,
                });
                foreach (var evidenceId in item.EvidenceIds)
                    if (await db.EvidenceItems.AnyAsync(e => e.Id == evidenceId, ct)
                        && !await db.KnowledgeEvidenceBindings.AnyAsync(b => b.EntryRevisionId == item.RevisionId
                            && b.EvidenceId == evidenceId && b.Role == "Source", ct))
                        db.KnowledgeEvidenceBindings.Add(new KnowledgeEvidenceBindingRow
                        {
                            EntryRevisionId = item.RevisionId, EvidenceId = evidenceId, Role = "Source",
                        });
                await ProjectAsync(db, item, actor, ct);
            }
            if (channel is null) db.KnowledgeChannels.Add(new KnowledgeChannelRow { Name = "default", ActiveReleaseId = release.Id });
            else
            {
                channel.ActiveReleaseId = release.Id;
                channel.RowVersion++;
            }
            if (expectedActiveReleaseId is Guid oldId)
            {
                var old = await db.KnowledgeReleases.SingleOrDefaultAsync(r => r.Id == oldId, ct);
                if (old is not null) { old.Status = nameof(KnowledgeReleaseStatus.Superseded); old.RowVersion++; }
            }
            if (faultInjector is not null) await faultInjector();
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return CommandResult<KnowledgeReleaseDto>.Ok(ToDto(release));
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or IOException)
        {
            await tx.RollbackAsync(ct);
            return ReleaseFail(AutomationErrorCodes.KnowledgeStale, "知识发布事务失败，未产生部分提交：" + ex.Message);
        }
    }

    public async Task<CommandResult> RevokeApprovalAsync(Guid approvalId, string reason, ActorContext actor,
        CancellationToken ct = default)
    {
        await using var db = factory.Create();
        if (!await db.KnowledgeReleaseApprovals.AnyAsync(a => a.Id == approvalId, ct))
            return CommandResult.Rejected(AutomationErrorCodes.NotFound, "找不到知识发布批准。");
        if (await db.KnowledgeApprovalRevocations.AnyAsync(r => r.ApprovalId == approvalId, ct))
            return CommandResult.Already();
        db.KnowledgeApprovalRevocations.Add(new KnowledgeApprovalRevocationRow
        {
            ApprovalId = approvalId, ActorIdentity = actor.ActorId, Reason = reason,
        });
        await db.SaveChangesAsync(ct);
        return CommandResult.Ok();
    }

    private static async Task<IReadOnlyList<Guid>> BoundEvidenceIdsAsync(ManualStudioDbContext db, Guid revisionId,
        CancellationToken ct) =>
        await db.KnowledgeEvidenceBindings.AsNoTracking().Where(b => b.EntryRevisionId == revisionId)
            .Select(b => b.EvidenceId).Distinct().ToListAsync(ct);

    private static async Task ProjectAsync(ManualStudioDbContext db, ProposedReleaseEntryManifest item, ActorContext actor,
        CancellationToken ct)
    {
        if (item.Kind == "Pattern")
        {
            var pattern = await db.LabelPatterns.FirstOrDefaultAsync(p => p.Regex == item.RawLabel, ct);
            var parameters = item.ParametersJson is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(item.ParametersJson);
            var template = parameters is not null && parameters.TryGetValue("template", out var t) ? t.GetString() : item.Description;
            var priority = parameters is not null && parameters.TryGetValue("priority", out var p) && p.TryGetInt32(out var n) ? n : 0;
            var patternMarker = ContextMarker(item.ContextRuleJson);
            if (pattern is null)
                db.LabelPatterns.Add(new LabelPattern
                {
                    Regex = item.RawLabel, Kind = Enum.Parse<ElementKind>(item.ElementKind), Template = template ?? "",
                    Priority = priority, Notes = ProjectionNotePrefix + patternMarker,
                });
            else if (AllowsProjection(pattern.Notes, patternMarker))
            {
                pattern.Kind = Enum.Parse<ElementKind>(item.ElementKind);
                pattern.Template = template ?? "";
                pattern.Priority = priority;
                pattern.Notes = ProjectionNotePrefix + patternMarker;
            }
            return;
        }

        var scope = ScopeOfKey(item.ScopeOwnerKey);
        if (scope is null) return;
        var (moduleScope, seriesId, machineId) = scope.Value;
        var marker = ContextMarker(item.ContextRuleJson);
        var entry = await db.LabelEntries.FirstOrDefaultAsync(l => l.Label == item.RawLabel && l.Scope == moduleScope
            && l.SeriesId == seriesId && l.MachineId == machineId, ct);
        if (entry is null)
        {
            db.LabelEntries.Add(new LabelEntry
            {
                Label = item.RawLabel, Aliases = [.. item.Aliases], Kind = Enum.Parse<ElementKind>(item.ElementKind),
                Description = item.Description, Scope = moduleScope, SeriesId = seriesId, MachineId = machineId,
                UpdatedAt = DateTime.Now, UpdatedBy = actor.ActorId, Notes = ProjectionNotePrefix + marker,
            });
            return;
        }
        if (!AllowsProjection(entry.Notes, marker)) return;
        if (entry.Description != item.Description)
            entry.History.Add(new LabelHistory(DateTime.Now, actor.ActorId, entry.Description));
        entry.Description = item.Description;
        entry.Aliases = [.. item.Aliases];
        entry.Kind = Enum.Parse<ElementKind>(item.ElementKind);
        entry.UpdatedAt = DateTime.Now;
        entry.UpdatedBy = actor.ActorId;
        entry.Notes = ProjectionNotePrefix + marker;
    }

    internal const string ProjectionNotePrefix = "知识发布投影 ";

    /// <summary>
    /// The compatibility table holds one row per label and scope, so only one applicability can be projected. A generic
    /// revision always wins (it is the safest fallback for legacy lookups); a context-specific variant never overwrites a
    /// row that belongs to a different applicability, because the versioned catalog remains the authority for variants.
    /// </summary>
    private static bool AllowsProjection(string? existingNotes, string marker)
    {
        if (string.IsNullOrWhiteSpace(existingNotes)) return marker == GenericContextMarker;
        if (existingNotes.Contains(marker, StringComparison.Ordinal)) return true;
        return marker == GenericContextMarker;
    }

    private const string GenericContextMarker = "ctx:generic";

    private static string ContextMarker(string? contextRuleJson)
    {
        var identity = ContextIdentity(contextRuleJson);
        return identity.Length == 0 ? GenericContextMarker : "ctx:" + identity[..12];
    }

    private static ProposedReleaseEntryManifest? FindEntry(IReadOnlyList<KnowledgeEntryRevisionRow> revisions,
        IReadOnlyDictionary<Guid, KnowledgeEntryRow> entries, string labelKey, string scopeOwner, string contextIdentity,
        string kind, string? parameters)
    {
        return revisions
            .Where(r => r.LabelKey == labelKey && r.ScopeOwnerKey == scopeOwner
                && entries.TryGetValue(r.EntryId, out var e) && e.Kind == kind
                && ContextIdentity(r.ContextRuleJson) == contextIdentity
                && (kind != "Pattern" || r.ParametersJson == parameters))
            .OrderByDescending(r => r.RevisionNo).FirstOrDefault() is { } revision
            ? new ProposedReleaseEntryManifest
            {
                EntryId = revision.EntryId, RevisionId = revision.Id, RevisionNo = revision.RevisionNo,
                RawLabel = revision.RawLabel, LabelKey = revision.LabelKey,
                Aliases = JsonSerializer.Deserialize<List<string>>(revision.AliasesJson) ?? [],
                Description = revision.Description, ElementKind = revision.ElementKind, Language = revision.Language,
                ScopeOwnerKey = revision.ScopeOwnerKey, ContextRuleJson = revision.ContextRuleJson,
                ParametersJson = revision.ParametersJson, ContentHash = revision.ContentHash,
            }
            : null;
    }

    private static (string Code, string Message)? ValidateProposal(IReadOnlyList<Proposed> proposal,
        IReadOnlyList<KnowledgeEntryRevisionDto> active, IReadOnlySet<Guid> newEntryIds)
    {
        var keys = new Dictionary<string, (Guid EntryId, string Hash, string Description)>(StringComparer.Ordinal);
        // Only entries this release actually writes are checked against each other; carried entries were validated when
        // they were first published and are compared with the new ones in the loop below.
        foreach (var item in proposal.Where(p => newEntryIds.Contains(p.Entry.EntryId)))
        {
            var e = item.Entry;
            foreach (var alias in new[] { e.RawLabel }.Concat(e.Aliases))
            {
                var key = $"{e.ScopeOwnerKey}|{item.ContextIdentity}|{TextMatching.Normalize(alias)}";
                if (keys.TryGetValue(key, out var existing))
                {
                    if (existing.Hash != e.ContentHash)
                        return (AutomationErrorCodes.KnowledgeAmbiguous, $"标签「{alias}」在同一范围与上下文下有不同说明，不能发布为唯一释义。");
                    if (existing.EntryId != e.EntryId)
                        return (AutomationErrorCodes.KnowledgeAliasConflict, $"别名或标签「{alias}」在同一范围与上下文下冲突。");
                }
                else keys[key] = (e.EntryId, e.ContentHash, e.Description);
            }
        }
        foreach (var item in proposal)
        {
            var e = item.Entry;
            foreach (var alias in new[] { e.RawLabel }.Concat(e.Aliases))
            {
                var key = TextMatching.Normalize(alias);
                foreach (var activeRevision in active.Where(a => a.ScopeOwnerKey == e.ScopeOwnerKey))
                {
                    var activeContext = ContextIdentity(activeRevision.ContextRuleJson);
                    // A generic explanation and a context-specific variant of the same label are different knowledge, not an
                    // alias conflict; only identical applicability can collide.
                    if (activeContext != item.ContextIdentity) continue;
                    if (TextMatching.Normalize(activeRevision.RawLabel) == key
                        || activeRevision.Aliases.Any(a => TextMatching.Normalize(a) == key))
                    {
                        if (activeRevision.EntryId != e.EntryId)
                            return (AutomationErrorCodes.KnowledgeAliasConflict, $"别名或标签「{alias}」与已发布知识冲突。");
                    }
                }
            }
        }
        return null;
    }

    private static async Task<IReadOnlyList<KnowledgeEntryRevisionDto>> LoadRevisionsAsync(ManualStudioDbContext db,
        Guid releaseId, CancellationToken ct)
    {
        var rows = await (from re in db.KnowledgeReleaseEntries.AsNoTracking()
                          join rev in db.KnowledgeEntryRevisions.AsNoTracking() on re.EntryRevisionId equals rev.Id
                          join entry in db.KnowledgeEntries.AsNoTracking() on rev.EntryId equals entry.Id
                          where re.ReleaseId == releaseId
                          select new { rev, entry.Kind }).ToListAsync(ct);
        return rows.Select(x => new KnowledgeEntryRevisionDto(x.rev.Id, x.rev.EntryId, x.rev.RevisionNo,
            Enum.TryParse<KnowledgeEntryKind>(x.Kind, out var kind) ? kind : KnowledgeEntryKind.Label,
            x.rev.RawLabel, x.rev.LabelKey,
            JsonSerializer.Deserialize<IReadOnlyList<string>>(x.rev.AliasesJson) ?? [],
            x.rev.Description, Enum.TryParse<ElementKind>(x.rev.ElementKind, out var ek) ? ek : ElementKind.Button,
            x.rev.Language, x.rev.ScopeOwnerKey, x.rev.ContextRuleJson, x.rev.ParametersJson,
            Enum.TryParse<KnowledgeOrigin>(x.rev.Origin, out var origin) ? origin : KnowledgeOrigin.Migration,
            Enum.TryParse<KnowledgeVerificationState>(x.rev.VerificationState, out var verification)
                ? verification : KnowledgeVerificationState.UnreviewedLegacy,
            x.rev.ContentHash, x.rev.CreatedAtUtc)).ToList();
    }

    private static string ContentHash(string kind, string rawLabel, string labelKey, IReadOnlyList<string> aliases,
        string description, string elementKind, string language, string scopeOwner, string? context, string? parameters) =>
        CanonicalJson.Hash(new
        {
            kind, rawLabel, labelKey, aliases, description, elementKind, language, scopeOwner, context, parameters,
        });

    private static string ContextIdentity(string? contextJson) =>
        string.IsNullOrWhiteSpace(contextJson) ? "" : CanonicalJson.HashJson(contextJson);

    /// <summary>True when the candidate context carries any real source condition (heading/机构, screen, direction, variant…).</summary>
    private static bool CandidateHasSourceConditions(string? contextJson)
    {
        if (string.IsNullOrWhiteSpace(contextJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(contextJson);
            var root = doc.RootElement;
            bool HasText(string name) => root.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString());
            bool HasItems(string name) => root.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any();
            return HasText("heading") || HasText("group") || HasText("screenTitle")
                || HasItems("direction") || HasItems("variant") || HasItems("mechanismTags") || HasItems("features");
        }
        catch (JsonException)
        {
            return true; // an unparsable context may still carry conditions: never generalize it silently.
        }
    }

    private static (string ScopeOwner, string? ContextJson) ParseScope(string? scopeJson)
    {
        if (string.IsNullOrWhiteSpace(scopeJson)) return (KnowledgeScopeKey.Builtin, null);
        try
        {
            var node = JsonNode.Parse(scopeJson) as JsonObject;
            if (node is null) return ("", null);
            var owner = node.TryGetPropertyValue("scopeOwnerKey", out var scope) && scope is JsonValue value
                && value.TryGetValue<string>(out var text) ? text : KnowledgeScopeKey.Builtin;
            node.Remove("scopeOwnerKey");
            return (owner, node.Count == 0 ? null : node.ToJsonString());
        }
        catch (JsonException)
        {
            return ("", null);
        }
    }

    private static string? ScopeOf(ModuleScope scope, int? seriesId, int? machineId) => scope switch
    {
        ModuleScope.Builtin => KnowledgeScopeKey.Builtin,
        ModuleScope.Series when seriesId is int s => KnowledgeScopeKey.Series(s),
        ModuleScope.Machine when machineId is int m => KnowledgeScopeKey.Machine(m),
        _ => null,
    };

    private static (ModuleScope Scope, int? SeriesId, int? MachineId)? ScopeOfKey(string scopeOwner)
    {
        if (scopeOwner == KnowledgeScopeKey.Builtin) return (ModuleScope.Builtin, null, null);
        if (scopeOwner.StartsWith("series:", StringComparison.Ordinal) && int.TryParse(scopeOwner.AsSpan(7), out var s))
            return (ModuleScope.Series, s, null);
        if (scopeOwner.StartsWith("machine:", StringComparison.Ordinal) && int.TryParse(scopeOwner.AsSpan(8), out var m))
            return (ModuleScope.Machine, null, m);
        return null;
    }

    private static KnowledgeReleaseDto ToDto(KnowledgeReleaseRow row) => new(
        row.Id, row.Version, row.ParentReleaseId, row.ManifestHash,
        Enum.TryParse<KnowledgeReleaseStatus>(row.Status, out var status) ? status : KnowledgeReleaseStatus.Prepared,
        row.ApprovalId, row.PublishedBy, row.PublishedAtUtc, row.RowVersion);

    private static KnowledgeReleasePreviewDto ToDto(KnowledgeReleasePreviewRow row) => new(
        row.Id, row.ExpectedActiveReleaseId, row.CandidateDecisionManifestBlobHash,
        row.CandidateDecisionManifestHash, row.ProposedReleaseManifestBlobHash,
        row.ProposedReleaseManifestHash, row.PreviewHash, row.Status);

    private static KnowledgeReleaseApprovalDto ToDto(KnowledgeReleaseApprovalRow row) => new(
        row.Id, row.PreviewId, row.PreviewHash, row.DecisionManifestHash, row.ExpectedActiveReleaseId,
        row.ActorIdentity,
        Enum.TryParse<KnowledgeOrigin>(row.Origin, out var origin) ? origin : KnowledgeOrigin.UserReview,
        row.CreatedAtUtc);

    private static CommandResult<KnowledgeReleasePreviewDto> PreviewFail(string code, string message) =>
        CommandResult<KnowledgeReleasePreviewDto>.Rejected(code, message);

    private static CommandResult<KnowledgeReleaseDto> ReleaseFail(string code, string message) =>
        CommandResult<KnowledgeReleaseDto>.Rejected(code, message);
}
