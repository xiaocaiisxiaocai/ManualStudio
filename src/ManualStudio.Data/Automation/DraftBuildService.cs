using System.Text.Json;
using ManualStudio.Assembly;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Automation.Contracts.Stages;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Automation;
using ManualStudio.Data.Knowledge;
using ManualStudio.Data.Publication;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Automation;

/// <summary>Assembles a full draft from template + knowledge release + evidence, then stores it as an immutable revision.</summary>
public sealed class DraftBuildService(DataContextFactory factory, IKnowledgeCatalog catalog)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<CommandResult<DraftRevisionDto>> BuildAsync(Guid workPackageId, Guid runId,
        IReadOnlyList<string> languages, long? expectedFenceToken = null, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        // Tracked on purpose: the work package header carries CurrentDraftRevisionId/CurrentStage, so the write below must
        // actually reach the database instead of being dropped on an AsNoTracking copy.
        var wp = await db.WorkPackages.SingleOrDefaultAsync(p => p.Id == workPackageId, ct);
        if (wp is null) return Fail(AutomationErrorCodes.NotFound, "找不到任务。");
        var runRow = await db.AutomationRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId && r.WorkPackageId == workPackageId, ct);
        if (runRow is null) return Fail(AutomationErrorCodes.NotFound, "找不到任务运行。");
        if (expectedFenceToken is long expected && runRow.FenceToken != expected)
            return Fail(AutomationErrorCodes.RunLeaseLost, "租约已失效，拒绝旧 worker 生成草稿。");
        if (runRow.CancelRequestedAtUtc is not null)
            return Fail(AutomationErrorCodes.RunCancelled, "运行已请求取消。");
        var machine = await db.Machines.AsNoTracking().Include(m => m.Series).SingleOrDefaultAsync(m => m.Id == wp.TargetMachineId, ct);
        if (machine is null) return Fail(AutomationErrorCodes.NotFound, "找不到目标机型。");
        var machines = await db.Machines.AsNoTracking().Include(m => m.Series).ToDictionaryAsync(m => m.Id, ct);
        var lineage = MachineLineage.Build(machine, id => machines.GetValueOrDefault(id));
        var template = wp.TemplateId is int templateId
            ? await db.Templates.AsNoTracking().SingleOrDefaultAsync(t => t.Id == templateId, ct)
            : await db.Templates.AsNoTracking().Where(t => t.SeriesId == lineage.SeriesId).FirstOrDefaultAsync(ct)
              ?? await db.Templates.AsNoTracking().FirstOrDefaultAsync(ct);
        template ??= new ManualTemplate { Name = "空白模板" };
        var title = ("操作說明書 " + machine.Code).Trim();
        string? manualNo = null;
        try
        {
            using var spec = JsonDocument.Parse(wp.TargetSpecJson);
            if (spec.RootElement.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String) title = t.GetString() ?? title;
            if (spec.RootElement.TryGetProperty("manualNo", out var n) && n.ValueKind == JsonValueKind.String) manualNo = n.GetString();
        }
        catch (JsonException) { }
        var built = ManualBuilder.Build(template, lineage, new EfModuleStore(db), title, manualNo ?? "");

        var release = await catalog.GetActiveReleaseAsync(ct);
        var releaseId = release.IsSuccess ? release.Value!.Id : (Guid?)null;
        var allowedRevisions = await db.SourceRevisions.AsNoTracking()
            .Where(r => db.SourceArtifacts.Any(a => a.Id == r.SourceArtifactId && a.WorkPackageId == workPackageId
                && a.CurrentRevisionId == r.Id))
            .Select(r => r.Id).ToListAsync(ct);
        var evidenceStore = new EvidenceStore(factory);
        var scope = new RunScope(workPackageId, runId, wp.RunGeneration, 0, null, ActorContext.System("draft-build"),
            wp.SourceSetHash, null, releaseId);
        var evidence = await evidenceStore.QueryAsync(new EvidenceQuery(allowedRevisions, [], null, null, null, [], null, 200),
            scope, ct);
        var claims = evidence.IsSuccess && evidence.Value is not null
            ? ClaimExtractor.Extract(evidence.Value.Items) : [];
        var profile = ProfileStage.Resolve(claims, wp.TargetSpecJson, machine.Code);

        var previousRevision = wp.CurrentDraftRevisionId is Guid previousId
            ? await LoadAsync(previousId, ct) : null;
        var request = new DraftAssemblyRequest(built.Manual, machine, lineage, new EfModuleStore(db),
            languages, releaseId, profile, previousRevision?.Value?.Document, title, manualNo);
        var assembled = await DraftAssembler.AssembleAsync(request, catalog, ct);
        var validation = DraftValidator.Validate(Guid.NewGuid(), assembled.Document, assembled.Changes,
            previousRevision?.Value?.Document);
        var issues = assembled.Issues.Concat(validation.Issues).ToList();
        var documentJson = JsonSerializer.Serialize(assembled.Document, JsonOptions);
        var changesJson = JsonSerializer.Serialize(assembled.Changes, JsonOptions);
        var issuesJson = JsonSerializer.Serialize(issues, JsonOptions);
        var treeHash = CanonicalJson.HashJson(documentJson);
        var changeHash = CanonicalJson.HashJson(changesJson);
        var contentHash = CanonicalJson.Hash(new { Tree = treeHash, Changes = changeHash });
        var inputHash = CanonicalJson.Hash(new
        {
            wp.SourceSetHash, wp.TargetMachineId, wp.TargetSpecJson, wp.TemplateId,
            Release = releaseId, Variables = lineage.MergedVariables(),
        });

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var freshRun = await db.AutomationRuns.AsNoTracking().SingleAsync(r => r.Id == runId, ct);
        if (expectedFenceToken is long fence && (freshRun.FenceToken != fence || freshRun.CancelRequestedAtUtc is not null))
        {
            await tx.RollbackAsync(ct);
            return Fail(AutomationErrorCodes.RunLeaseLost, "租约已失效或运行已取消，未写入草稿。");
        }
        var draft = await db.AutomationDrafts.SingleOrDefaultAsync(d => d.WorkPackageId == workPackageId, ct);
        if (draft is null)
        {
            draft = new AutomationDraftRow { WorkPackageId = workPackageId };
            db.AutomationDrafts.Add(draft);
        }
        var revisionNo = (await db.DraftRevisions.Where(r => r.DraftId == draft.Id)
            .MaxAsync(r => (int?)r.RevisionNo, ct) ?? 0) + 1;
        var revision = new DraftRevisionRow
        {
            DraftId = draft.Id, RevisionNo = revisionNo, BaseManualId = assembled.Document.BaseManualId,
            BaseManualHash = assembled.BaseIdentity.BaseManualHash, InputSnapshotHash = inputHash,
            SourceSetHash = wp.SourceSetHash, KnowledgeReleaseId = releaseId,
            MachineProfileJson = assembled.Document.MachineProfileJson, DraftTreeBlobHash = treeHash,
            ChangeSetHash = changeHash, ContentHash = contentHash, CreatedByRunId = runId,
            DocumentJson = documentJson, ChangesJson = changesJson, IssuesJson = issuesJson,
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.DraftRevisions.Add(revision);
        draft.CurrentRevisionId = revision.Id;
        draft.RowVersion++;
        foreach (var binding in assembled.Bindings)
            db.ElementKnowledgeBindings.Add(new ElementKnowledgeBindingRow
            {
                DraftRevisionId = revision.Id, NodeKey = binding.NodeKey, BlockId = binding.BlockId,
                ElementId = binding.ElementId, KnowledgeReleaseId = binding.KnowledgeReleaseId,
                EntryRevisionId = binding.EntryRevisionId, MatchKind = binding.MatchKind,
                AppliedDescriptionHash = binding.AppliedDescriptionHash, Origin = binding.Origin.ToString(),
                ReviewState = binding.ReviewState.ToString(),
            });
        wp.CurrentDraftRevisionId = revision.Id;
        wp.CurrentStage = nameof(AutomationStage.PrepareReview);
        wp.UpdatedAtUtc = DateTime.UtcNow;
        wp.RowVersion++;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var dto = new DraftRevisionDto(revision.Id, revision.DraftId, revisionNo, revision.BaseManualId,
            revision.BaseManualHash, inputHash, wp.SourceSetHash, releaseId, revision.MachineProfileJson,
            treeHash, null, changeHash, contentHash, runId, revision.CreatedAtUtc,
            assembled.Document, assembled.Changes, issues);
        return CommandResult<DraftRevisionDto>.Ok(dto);
    }

    public async Task<CommandResult<DraftRevisionDto>> LoadAsync(Guid revisionId, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var row = await db.DraftRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == revisionId, ct);
        if (row is null) return Fail(AutomationErrorCodes.NotFound, "找不到草稿修订。");
        var document = JsonSerializer.Deserialize<DraftDocument>(row.DocumentJson, JsonOptions);
        var changes = JsonSerializer.Deserialize<List<ChangeOperationDto>>(row.ChangesJson, JsonOptions) ?? [];
        var issues = JsonSerializer.Deserialize<List<ValidationIssue>>(row.IssuesJson, JsonOptions) ?? [];
        if (document is null) return Fail(AutomationErrorCodes.DraftStale, "草稿内容无法读取。");
        return CommandResult<DraftRevisionDto>.Ok(new DraftRevisionDto(row.Id, row.DraftId, row.RevisionNo,
            row.BaseManualId, row.BaseManualHash, row.InputSnapshotHash, row.SourceSetHash, row.KnowledgeReleaseId,
            row.MachineProfileJson, row.DraftTreeBlobHash, row.TranslationSnapshotHash, row.ChangeSetHash,
            row.ContentHash, row.CreatedByRunId, row.CreatedAtUtc, document, changes, issues));
    }

    public async Task<CommandResult<DraftRevisionDto>> LoadLatestAsync(Guid workPackageId, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var id = await (from d in db.AutomationDrafts join r in db.DraftRevisions on d.CurrentRevisionId equals r.Id
                        where d.WorkPackageId == workPackageId select r.Id).SingleOrDefaultAsync(ct);
        return id == Guid.Empty
            ? Fail(AutomationErrorCodes.NotFound, "任务还没有草稿。")
            : await LoadAsync(id, ct);
    }

    /// <summary>
    /// Marks every open review package of the revision as stale. Draft revisions themselves are append-only, so the
    /// durable evidence of staleness is the package status plus a task event, never a silent return value.
    /// </summary>
    public async Task<CommandResult<DraftRevisionRef>> MarkStaleAsync(Guid revisionId, string reason, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var row = await db.DraftRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == revisionId, ct);
        if (row is null) return CommandResult<DraftRevisionRef>.Rejected(AutomationErrorCodes.NotFound, "找不到草稿修订。");
        var affected = await db.ReviewPackages
            .Where(p => p.DraftRevisionId == revisionId
                        && (p.Status == nameof(ReviewPackageStatus.Ready) || p.Status == nameof(ReviewPackageStatus.Preparing)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Status, nameof(ReviewPackageStatus.Stale))
                .SetProperty(p => p.RowVersion, p => p.RowVersion + 1), ct);
        _ = affected;
        var package = await (from d in db.AutomationDrafts.AsNoTracking()
                             where d.Id == row.DraftId
                             select d.WorkPackageId).SingleOrDefaultAsync(ct);
        if (package != Guid.Empty)
        {
            var wp = await db.WorkPackages.AsNoTracking().SingleAsync(p => p.Id == package, ct);
            await new TaskStore(factory).AppendEventAsync(package, wp.CurrentRunId ?? Guid.Empty, "draft.stale", reason,
                $"{{\"draftRevisionId\":\"{revisionId:D}\"}}", ct);
        }
        return CommandResult<DraftRevisionRef>.Ok(new DraftRevisionRef(row.DraftId, row.Id, row.RevisionNo,
            row.ContentHash, row.ChangeSetHash));
    }

    /// <summary>
    /// Materialises human review decisions into a new immutable draft revision: rejected placeholder/description changes
    /// are reverted, edited descriptions replace the proposal, and deferred or untouched content keeps its state. The
    /// returned revision is what a new review package must be prepared from; publishing the old package stays blocked.
    /// </summary>
    public async Task<CommandResult<DraftRevisionDto>> ApplyDecisionsAsync(Guid draftRevisionId, string expectedContentHash,
        IReadOnlyList<ReviewOperationDto> operations, IReadOnlyDictionary<Guid, ReviewDecisionItem> decisions,
        CancellationToken ct = default)
    {
        var loaded = await LoadAsync(draftRevisionId, ct);
        if (!loaded.IsSuccess) return loaded;
        var revision = loaded.Value!;
        if (revision.ContentHash != expectedContentHash)
            return Fail(AutomationErrorCodes.DraftStale, "草稿内容已变化，请重新准备审核包。");
        if (decisions.Count == 0)
            return Fail(AutomationErrorCodes.SourceInvalid, "没有可应用的审核决定。");

        var byId = operations.ToDictionary(o => o.OperationId);
        var keptChanges = new List<ChangeOperationDto>();
        // Element identities are per instance: one library screen module can be referenced by several chapters, and those
        // nodes then share the same Block/Element GUIDs. Keying by ElementId alone edited every copy.
        var descriptions = new Dictionary<(Guid NodeKey, Guid BlockId, Guid ElementId), string>();
        var pendingEdits = new List<(Guid NodeKey, string Text)>();
        var rejectedModules = new HashSet<Guid>();
        var editedModules = new Dictionary<Guid, string>();
        var reverted = 0;
        var edited = 0;
        foreach (var change in revision.Changes)
        {
            var decision = decisions.GetValueOrDefault(change.OperationId);
            var status = change.Status;
            var after = change.AfterPreview;
            if (decision is not null)
            {
                if (decision.Action == ReviewDecisionAction.Reject)
                {
                    if (change.Kind == ChangeOperationKind.FillElementDescription
                        && ElementTarget(change.AfterPayloadJson) is { } target)
                    {
                        descriptions[target] = change.BeforePreview ?? "";
                        reverted++;
                        continue;
                    }
                    if (change.Kind == ChangeOperationKind.CreateLocalModule
                        && PayloadNodeKey(change.AfterPayloadJson) is Guid rejectedNode)
                    {
                        rejectedModules.Add(rejectedNode);
                        reverted++;
                        keptChanges.Add(change with { Status = OperationReviewStatus.Rejected, AfterPreview = "" });
                        continue;
                    }
                    if (ContentNeutral(change.Kind))
                    {
                        reverted++;
                        continue;
                    }
                    return Fail(AutomationErrorCodes.ReviewBlocked,
                        $"操作「{change.Title ?? change.Kind.ToString()}」是内容变更，不能只靠审核决定回退；请重新生成草稿后再审查。");
                }
                if (decision.Action == ReviewDecisionAction.AcceptEdited)
                {
                    if (change.Kind == ChangeOperationKind.FillElementDescription
                        && ElementTarget(change.AfterPayloadJson) is { } editTarget
                        && !string.IsNullOrWhiteSpace(decision.EditedPayloadJson))
                    {
                        descriptions[editTarget] = decision.EditedPayloadJson.Trim();
                        status = OperationReviewStatus.AcceptedEdited;
                        after = decision.EditedPayloadJson.Trim();
                        edited++;
                    }
                    else if (change.Kind == ChangeOperationKind.CreateLocalModule
                             && PayloadNodeKey(change.AfterPayloadJson) is Guid editedNode
                             && !string.IsNullOrWhiteSpace(decision.EditedPayloadJson))
                    {
                        // The review page edits a module as plain text. Replacing the AI blocks with one paragraph loses
                        // their formatting but guarantees the delivered Word contains exactly what the person approved.
                        editedModules[editedNode] = decision.EditedPayloadJson.Trim();
                        status = OperationReviewStatus.AcceptedEdited;
                        after = decision.EditedPayloadJson.Trim();
                        edited++;
                        keptChanges.Add(change with { Status = status, AfterPreview = after });
                        continue;
                    }
                    else
                    {
                        return Fail(AutomationErrorCodes.ReviewBlocked,
                            $"操作「{change.Title ?? change.Kind.ToString()}」的修改后接受尚未支持，请重新生成草稿。");
                    }
                }
                else if (decision.Action == ReviewDecisionAction.RequestRewrite)
                {
                    return Fail(AutomationErrorCodes.ReviewBlocked, "已请求重写；请重新生成草稿后再准备审核包。");
                }
                else if (decision.Action == ReviewDecisionAction.Accept)
                {
                    status = OperationReviewStatus.Accepted;
                }
            }
            keptChanges.Add(change with { Status = status, AfterPreview = after });
        }
        // A ResolveIssue operation is synthesized from a draft issue and has no matching change. Accepting it confirms the
        // pending text, so the marker must be removed from the content — otherwise the delivered Word still says 待確認.
        // An edited acceptance replaces the marker with the reviewer's text.
        foreach (var (operationId, decision) in decisions)
        {
            if (!byId.TryGetValue(operationId, out var operation)) continue;
            if (operation.Kind != ChangeOperationKind.ResolveIssue || operation.NodeKey is not Guid nodeKey) continue;
            if (decision.Action == ReviewDecisionAction.Accept)
                pendingEdits.Add((nodeKey, ""));
            else if (decision.Action == ReviewDecisionAction.AcceptEdited
                     && !string.IsNullOrWhiteSpace(decision.EditedPayloadJson))
                pendingEdits.Add((nodeKey, decision.EditedPayloadJson.Trim()));
        }
        foreach (var edit in pendingEdits)
        {
            var confirmed = edit.Text.Length == 0;
            keptChanges.Add(new ChangeOperationDto(Guid.NewGuid(), ChangeOperationKind.ResolveIssue,
                JsonSerializer.Serialize(new { nodeKey = edit.NodeKey.ToString("D") }), null,
                CanonicalJson.Serialize(new ResolveIssuePayload(ReleaseGate.PendingCode,
                    JsonSerializer.Serialize(new { confirmedText = edit.Text }))),
                [], ChangeOrigin.Human, ReviewRequirement.NeedsReview, [],
                confirmed ? OperationReviewStatus.Accepted : OperationReviewStatus.AcceptedEdited,
                confirmed ? "人工确認待確認內容" : "人工修改並确认待确认内容", null, edit.Text));
        }
        edited += pendingEdits.Count;
        if (reverted == 0 && edited == 0 && rejectedModules.Count == 0 && editedModules.Count == 0)
            return Fail(AutomationErrorCodes.SourceInvalid, "这些决定不改变草稿内容（已接受或推迟），无需重建。");

        var document = ApplyDecisions(revision.Document, descriptions, pendingEdits, rejectedModules, editedModules);
        return await PersistRevisionAsync(revision, document, keptChanges, descriptions.Keys, ct);
    }

    private static Guid? PayloadNodeKey(string json)
    {
        try
        {
            var node = JsonDocument.Parse(json).RootElement;
            return node.TryGetProperty("NodeKey", out var key) && key.TryGetGuid(out var id)
                ? id
                : node.TryGetProperty("nodeKey", out var lower) && lower.TryGetGuid(out var lowerId) ? lowerId : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes model-drafted blocks into modules that had no content. Drafted text is an AI change: it becomes a NeedsReview
    /// operation on a new immutable revision, never an in-place edit of the draft a person is reviewing.
    /// </summary>
    public async Task<CommandResult<DraftRevisionDto>> ApplyDraftedContentAsync(Guid workPackageId,
        IReadOnlyDictionary<Guid, IReadOnlyList<Block>> drafted, CancellationToken ct = default,
        RunScope? runScope = null, IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>? evidenceByNode = null)
    {
        if (drafted.Count == 0) return Fail(AutomationErrorCodes.SourceInvalid, "没有可写入的起草内容。");
        var latest = await LoadLatestAsync(workPackageId, ct);
        if (!latest.IsSuccess) return latest;
        var revision = latest.Value!;
        var changes = revision.Changes.ToList();
        var applied = 0;
        DraftNodeDto Visit(DraftNodeDto node)
        {
            if (drafted.TryGetValue(node.NodeKey, out var blocks) && node.Content is { } content)
            {
                content = content with { Blocks = blocks.Select(block => block.Clone()).ToList() };
                applied++;
                var preview = string.Join(" ", blocks.SelectMany(block => block.Texts())).Trim();
                changes.Add(new ChangeOperationDto(Guid.NewGuid(), ChangeOperationKind.CreateLocalModule,
                    JsonSerializer.Serialize(new { nodeKey = node.NodeKey.ToString("D") }), null,
                    CanonicalJson.Serialize(new { NodeKey = node.NodeKey, Blocks = blocks }),
                    evidenceByNode?.GetValueOrDefault(node.NodeKey) ?? [],
                    ChangeOrigin.Ai, ReviewRequirement.NeedsReview, [RiskCodes.MissingEvidence],
                    OperationReviewStatus.NeedsReview, $"AI 起草：{content.Title}", null,
                    preview.Length > 200 ? preview[..200] : preview));
                return node with { Content = content, Children = node.Children.Select(Visit).ToList() };
            }
            return node with { Children = node.Children.Select(Visit).ToList() };
        }
        var document = revision.Document with { Roots = revision.Document.Roots.Select(Visit).ToList() };
        if (applied == 0) return Fail(AutomationErrorCodes.SourceInvalid, "没有与草稿匹配的空模块，未写入任何起草内容。");
        return await PersistRevisionAsync(revision, document, changes, [], ct, runScope);
    }

    /// <summary>
    /// Stores one new immutable revision and moves the draft head. Element bindings survive except for the instances whose
    /// description was edited; every open review package of the previous revision becomes stale.
    /// </summary>
    private async Task<CommandResult<DraftRevisionDto>> PersistRevisionAsync(DraftRevisionDto revision,
        DraftDocument document, IReadOnlyList<ChangeOperationDto> changes,
        IEnumerable<(Guid NodeKey, Guid BlockId, Guid ElementId)> editedInstances, CancellationToken ct,
        RunScope? runScope = null)
    {
        var edited = editedInstances.ToHashSet();
        var documentJson = JsonSerializer.Serialize(document, JsonOptions);
        var changesJson = JsonSerializer.Serialize(changes, JsonOptions);
        var newRevisionId = Guid.NewGuid();
        var validation = DraftValidator.Validate(newRevisionId, document, changes, revision.Document);
        var issues = validation.Issues
            .Concat(revision.Issues.Where(i => !i.Blocking && i.Code != ReleaseGate.PendingCode))
            .GroupBy(i => (i.Code, i.Message, i.NodeKey))
            .Select(g => g.First())
            .ToList();
        var issuesJson = JsonSerializer.Serialize(issues, JsonOptions);
        var treeHash = CanonicalJson.HashJson(documentJson);
        var changeHash = CanonicalJson.HashJson(changesJson);
        var contentHash = CanonicalJson.Hash(new { Tree = treeHash, Changes = changeHash });

        await using var db = factory.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var draftRow = await db.AutomationDrafts.SingleAsync(d => d.Id == revision.DraftId, ct);
        // The write is fenced inside the transaction: a result that arrives after a cancel, a takeover or a newer
        // generation must not add a revision, and a head moved by another writer invalidates this attempt entirely.
        if (draftRow.CurrentRevisionId != revision.Id)
            return CommandResult<DraftRevisionDto>.Conflict(AutomationErrorCodes.ReviewConflict,
                "草稿已有更新的修订，本次结果不再写入。");
        if (runScope is { } run)
        {
            var package = await db.WorkPackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == run.WorkPackageId, ct);
            var runRow = await db.AutomationRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == run.RunId, ct);
            var fenced = package is null || runRow is null
                || !Enum.TryParse<WorkPackageStatus>(package.Status, out var status)
                || status != WorkPackageStatus.Running
                || package.CurrentRunId != run.RunId || package.RunGeneration != run.RunGeneration
                || runRow.Status != nameof(WorkPackageStatus.Running) || runRow.EndedAtUtc is not null;
            if (fenced)
                return CommandResult<DraftRevisionDto>.Cancelled("任务已取消或被接管，迟到的模型结果不再写入草稿。");
        }
        var revisionNo = (await db.DraftRevisions.Where(r => r.DraftId == revision.DraftId)
            .MaxAsync(r => (int?)r.RevisionNo, ct) ?? 0) + 1;
        var row = new DraftRevisionRow
        {
            Id = newRevisionId, DraftId = revision.DraftId, RevisionNo = revisionNo,
            BaseManualId = revision.BaseManualId, BaseManualHash = revision.BaseManualHash,
            InputSnapshotHash = revision.InputSnapshotHash, SourceSetHash = revision.SourceSetHash,
            KnowledgeReleaseId = revision.KnowledgeReleaseId, MachineProfileJson = revision.MachineProfileJson,
            DraftTreeBlobHash = treeHash, ChangeSetHash = changeHash, ContentHash = contentHash,
            CreatedByRunId = revision.CreatedByRunId, DocumentJson = documentJson, ChangesJson = changesJson,
            IssuesJson = issuesJson, CreatedAtUtc = DateTime.UtcNow,
        };
        db.DraftRevisions.Add(row);
        draftRow.CurrentRevisionId = row.Id;
        draftRow.RowVersion++;
        var bindings = await db.ElementKnowledgeBindings.AsNoTracking()
            .Where(b => b.DraftRevisionId == revision.Id).ToListAsync(ct);
        foreach (var binding in bindings.Where(b => !edited.Contains((b.NodeKey, b.BlockId, b.ElementId))))
            db.ElementKnowledgeBindings.Add(new ElementKnowledgeBindingRow
            {
                DraftRevisionId = row.Id, NodeKey = binding.NodeKey, BlockId = binding.BlockId,
                ElementId = binding.ElementId, KnowledgeReleaseId = binding.KnowledgeReleaseId,
                EntryRevisionId = binding.EntryRevisionId, MatchKind = binding.MatchKind,
                AppliedDescriptionHash = binding.AppliedDescriptionHash, Origin = binding.Origin,
                ReviewState = binding.ReviewState,
            });
        var draftPackageId = await db.WorkPackages.Where(p => db.AutomationDrafts
            .Any(d => d.Id == revision.DraftId && d.WorkPackageId == p.Id)).Select(p => p.Id).SingleAsync(ct);
        var wp = await db.WorkPackages.SingleAsync(p => p.Id == draftPackageId, ct);
        wp.CurrentDraftRevisionId = row.Id;
        wp.UpdatedAtUtc = DateTime.UtcNow;
        wp.RowVersion++;
        await db.ReviewPackages
            .Where(p => p.DraftRevisionId == revision.Id
                        && (p.Status == nameof(ReviewPackageStatus.Ready) || p.Status == nameof(ReviewPackageStatus.Preparing)))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, nameof(ReviewPackageStatus.Stale))
                .SetProperty(p => p.RowVersion, p => p.RowVersion + 1), ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return CommandResult<DraftRevisionDto>.Ok(new DraftRevisionDto(row.Id, row.DraftId, revisionNo,
            revision.BaseManualId, revision.BaseManualHash, revision.InputSnapshotHash, revision.SourceSetHash,
            revision.KnowledgeReleaseId, revision.MachineProfileJson, treeHash, null, changeHash, contentHash,
            revision.CreatedByRunId, row.CreatedAtUtc, document, changes, issues));
    }

    private static bool ContentNeutral(ChangeOperationKind kind) =>
        kind is ChangeOperationKind.MapModel or ChangeOperationKind.SetProfileFact or ChangeOperationKind.ResolveIssue;

    /// <summary>
    /// Reads the three ids the operation targets. The payload is canonical JSON (PascalCase, string enums), so only the
    /// ids are read instead of binding the whole record, which would fail on the enum representation.
    /// </summary>
    private static (Guid NodeKey, Guid BlockId, Guid ElementId)? ElementTarget(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (!TryGuid(document.RootElement, "NodeKey", out var nodeKey)
                || !TryGuid(document.RootElement, "BlockId", out var blockId)
                || !TryGuid(document.RootElement, "ElementId", out var elementId)) return null;
            return (nodeKey, blockId, elementId);
        }
        catch (JsonException)
        {
            return null;
        }

        static bool TryGuid(JsonElement element, string name, out Guid value)
        {
            value = Guid.Empty;
            foreach (var property in element.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String
                    && Guid.TryParse(property.Value.GetString(), out value))
                    return true;
            return false;
        }
    }

    /// <summary>
    /// Applies element-description decisions per instance (node + block + element) and confirms pending markers in the
    /// matching node only, so editing one copy of a shared screen module never changes another chapter.
    /// </summary>
    private static DraftDocument ApplyDecisions(DraftDocument document,
        IReadOnlyDictionary<(Guid NodeKey, Guid BlockId, Guid ElementId), string> descriptions,
        IReadOnlyList<(Guid NodeKey, string Text)> pendingEdits,
        IReadOnlySet<Guid> rejectedModules, IReadOnlyDictionary<Guid, string> editedModules)
    {
        if (descriptions.Count == 0 && pendingEdits.Count == 0
            && rejectedModules.Count == 0 && editedModules.Count == 0) return document;
        var confirmations = pendingEdits.GroupBy(e => e.NodeKey)
            .ToDictionary(g => g.Key, g => g.Last().Text);
        DraftNodeDto Visit(DraftNodeDto node)
        {
            var title = node.Title;
            var content = node.Content;
            var confirmed = confirmations.TryGetValue(node.NodeKey, out var replacement);
            if (confirmed)
            {
                title = ConfirmPending(title, replacement!);
                if (content is not null)
                {
                    content = content with { Title = ConfirmPending(content.Title, replacement!) ?? content.Title };
                }
            }
            if (content is { } current)
            {
                if (rejectedModules.Contains(node.NodeKey))
                {
                    // The module was empty before the AI draft; rejecting restores that empty state, and the release gate
                    // then blocks publication until a person writes the chapter.
                    content = current with { Blocks = [] };
                }
                else if (editedModules.TryGetValue(node.NodeKey, out var editedText))
                {
                    content = current with { Blocks = [new ParagraphBlock { Text = editedText }] };
                }
                else
                {
                    foreach (var block in current.Blocks)
                    {
                        if (confirmed)
                            block.MapTexts(text => ConfirmPending(text, replacement!) ?? text);
                        if (block is not ScreenBlock screen) continue;
                        foreach (var element in screen.Elements)
                            if (descriptions.TryGetValue((node.NodeKey, screen.Id, element.Id), out var description))
                                element.Description = description;
                    }
                }
            }
            return node with { Title = title, Content = content, Children = node.Children.Select(Visit).ToList() };
        }
        return document with { Roots = document.Roots.Select(Visit).ToList() };
    }

    private const string PendingMarker = "【待確認】";
    private const string PendingMarkerSimplified = "【待确认】";

    /// <summary>Replaces the pending marker with what the reviewer confirmed; returns the input when there is none.</summary>
    private static string? ConfirmPending(string? text, string replacement)
    {
        if (text is null) return null;
        if (!text.Contains(PendingMarker, StringComparison.Ordinal)
            && !text.Contains(PendingMarkerSimplified, StringComparison.Ordinal)) return text;
        return text.Replace(PendingMarker, replacement, StringComparison.Ordinal)
            .Replace(PendingMarkerSimplified, replacement, StringComparison.Ordinal);
    }

    private static CommandResult<DraftRevisionDto> Fail(string code, string message) =>
        CommandResult<DraftRevisionDto>.Rejected(code, message);
}
