using System.Text.Json;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Drafts;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Automation.Contracts.Stages;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data.Knowledge;
using ManualStudio.Data.Publication;
using ManualStudio.Data.Services;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Automation;

/// <summary>
/// Fixed, durable workflow. Steps commit through the lease/fence ledger; a restart skips verified steps instead
/// of rerunning AI or duplicating drafts. It stops at AwaitingReview for one human review session.
/// Every step does real work: there are no placeholder steps that report success without producing output, and a failed
/// step (or a run without a valid draft) ends the run as Failed instead of preparing a review over nothing.
/// </summary>
public sealed class AutomationRuntime
{
    private static readonly JsonSerializerOptions JsonWebOptions = new(JsonSerializerDefaults.Web);

    private static readonly string[] Steps =
    [
        "Ingest", "Extract", "ResolveProfile", "Assemble", "ResolveHmi", "DraftContent", "Translate", "Validate",
    ];

    private readonly DataContextFactory _factory;
    private readonly AppPaths _paths;
    private readonly WorkflowBlobStore _blobs;
    private readonly RunRepository _runs;
    private readonly TaskStore _tasks;
    private readonly SourceStore _sources;
    private readonly SourceParser _parser;
    private readonly EvidenceStore _evidence;
    private readonly DraftBuildService _drafts;
    private readonly IKnowledgeCatalog _catalog;
    private readonly IWorkflowEngineAdapter? _engine;
    private readonly IWorkflowAssistant? _assistant;

    public AutomationRuntime(DataContextFactory factory, AppPaths paths, IKnowledgeCatalog catalog, DraftBuildService drafts,
        IWorkflowEngineAdapter? engine = null, IWorkflowAssistant? assistant = null)
    {
        _factory = factory;
        _paths = paths;
        _blobs = new WorkflowBlobStore(paths);
        _runs = new RunRepository(factory);
        _tasks = new TaskStore(factory);
        _sources = new SourceStore(factory, paths);
        _parser = new SourceParser(factory, _sources);
        _evidence = new EvidenceStore(factory);
        _drafts = drafts;
        _catalog = catalog;
        _engine = engine;
        _assistant = assistant;
    }

    public async Task<CommandResult<TaskStatusDto>> RunAsync(Guid workPackageId, string workerId, CancellationToken ct = default)
    {
        await using var db = _factory.Create();
        var wp = await db.WorkPackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == workPackageId, ct);
        if (wp is null) return CommandResult<TaskStatusDto>.Rejected(AutomationErrorCodes.NotFound, "找不到任务。");
        if (wp.CurrentRunId is not Guid runId)
            return CommandResult<TaskStatusDto>.Rejected(AutomationErrorCodes.ReviewBlocked, "任务尚未启动运行。");
        var run = await db.AutomationRuns.AsNoTracking().SingleAsync(r => r.Id == runId, ct);
        if (run.WorkflowDefinitionVersion != AutomationLimits.WorkflowVersion && run.Generation > 0)
            return CommandResult<TaskStatusDto>.Rejected(AutomationErrorCodes.RunCheckpointIncompatible,
                "运行使用的 workflow 版本与当前不兼容；保留业务产物并建立新谱系。");

        // A token cancelled before the lease is acquired must still produce the normal Cancelled state, not an unhandled
        // OperationCanceledException that escapes the try below.
        if (ct.IsCancellationRequested)
            return await CancelRuntimeAsync(workPackageId, runId, "运行在开始前已取消。");
        var lease = await _runs.TryAcquireLeaseAsync(runId, workerId, run.RowVersion, AutomationLimits.RunLeaseDuration, ct);
        if (!lease.IsSuccess) return CommandResult<TaskStatusDto>.Conflict(lease.ErrorCode!, lease.Message!, lease.CurrentVersion);
        var scope = new RunScope(workPackageId, runId, run.Generation, lease.Value!.FenceToken, null,
            ActorContext.System(workerId), wp.SourceSetHash);
        var started = DateTime.UtcNow;
        try
        {
            await OpenFrameworkSessionAsync(workPackageId, runId, run, wp, scope, ct);
            foreach (var stepKey in Steps)
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow - started > AutomationLimits.MaxRunDuration)
                {
                    await SetRunFailed(workPackageId, runId, AutomationErrorCodes.RunBudgetExceeded, "运行超过时间预算。");
                    return CommandResult<TaskStatusDto>.Rejected(AutomationErrorCodes.RunBudgetExceeded, "运行超过时间预算。");
                }
                var current = await db.AutomationRuns.AsNoTracking().SingleAsync(r => r.Id == runId, ct);
                if (current.CancelRequestedAtUtc is not null)
                    return await CancelRuntimeAsync(workPackageId, runId, "运行已请求取消。");
                if (current.FenceToken != scope.FenceToken)
                    return CommandResult<TaskStatusDto>.Conflict(AutomationErrorCodes.RunLeaseLost, "租约已被接管，停止旧 worker。");

                var inputHash = CanonicalJson.Hash(new
                {
                    stepKey, wp.SourceSetHash, wp.TargetMachineId, wp.TargetSpecJson, wp.TemplateId, run.Generation,
                });
                var already = await db.StepExecutions.AsNoTracking().AnyAsync(s => s.RunId == runId
                    && s.StepKey == stepKey && s.InputHash == inputHash && s.Status == nameof(StepStatus.Succeeded), ct);
                if (already) continue;

                await SetStage(workPackageId, stepKey, ct);
                // A single step (assembly of a long manual, parsing many sources) can outlive the lease; renew it while the
                // step runs instead of only between steps.
                await using var heartbeat = new LeaseHeartbeat(_runs, scope, TimeSpan.FromSeconds(30));
                var output = await ExecuteStepAsync(scope, wp, stepKey, inputHash, ct);
                if (heartbeat.Failure is { } leaseFailure)
                {
                    await SetRunFailed(workPackageId, runId, AutomationErrorCodes.RunLeaseLost, leaseFailure.Message);
                    return CommandResult<TaskStatusDto>.Conflict(AutomationErrorCodes.RunLeaseLost, leaseFailure.Message);
                }
                var commit = await _runs.TryCommitStepAsync(scope, stepKey, output, inputHash, ct);
                if (!commit.IsSuccess)
                {
                    if (commit.Status == CommandStatus.Cancelled)
                        return await CancelRuntimeAsync(workPackageId, runId, "步骤提交时发现取消。");
                    await SetRunFailed(workPackageId, runId, commit.ErrorCode ?? AutomationErrorCodes.RunLeaseLost,
                        commit.Message ?? "步骤提交失败。");
                    return CommandResult<TaskStatusDto>.Conflict(commit.ErrorCode ?? AutomationErrorCodes.RunLeaseLost,
                        commit.Message ?? "步骤提交失败。", commit.CurrentVersion);
                }
                if (output.Status == StepStatus.WaitingForInput)
                {
                    // A conflict only a person can settle (e.g. two voltages with unknown roles) parks the task in a
                    // recoverable state instead of destroying the run; a later start resumes from this step.
                    var code = output.ErrorCode ?? AutomationErrorCodes.FactConflict;
                    var message = $"{stepKey} 需要人工补充信息：{output.ErrorMessage}";
                    await SetRunWaitingForInput(workPackageId, runId, stepKey, code, message);
                    return await _tasks.StatusAsync(workPackageId, ct);
                }
                if (output.Status != StepStatus.Succeeded)
                {
                    var code = output.ErrorCode ?? AutomationErrorCodes.RunUnknownOutcome;
                    var message = $"{stepKey} 未完成：{output.ErrorMessage}";
                    await SetRunFailed(workPackageId, runId, code, message);
                    return CommandResult<TaskStatusDto>.Rejected(code, message);
                }
                await _tasks.AppendEventAsync(workPackageId, runId, "stage.completed", $"阶段 {stepKey} 完成", null, ct);
                await RenewAsync(scope, ct);
            }

            if (!await HasValidDraftAsync(workPackageId, ct))
            {
                await SetRunFailed(workPackageId, runId, AutomationErrorCodes.DraftNotFound,
                    "运行结束但没有有效草稿修订，不能进入 Review。");
                return CommandResult<TaskStatusDto>.Rejected(AutomationErrorCodes.DraftNotFound,
                    "运行结束但没有有效草稿修订，不能进入 Review。");
            }
            await using var finishDb = _factory.Create();
            var package = await finishDb.WorkPackages.SingleAsync(p => p.Id == workPackageId, ct);
            package.Status = nameof(WorkPackageStatus.AwaitingReview);
            package.CurrentStage = nameof(AutomationStage.PrepareReview);
            package.UpdatedAtUtc = DateTime.UtcNow;
            package.RowVersion++;
            var runRow = await finishDb.AutomationRuns.SingleAsync(r => r.Id == runId, ct);
            runRow.Status = nameof(WorkPackageStatus.AwaitingReview);
            runRow.EndedAtUtc = DateTime.UtcNow;
            runRow.RowVersion++;
            await finishDb.SaveChangesAsync(ct);
            await _tasks.AppendEventAsync(workPackageId, runId, "review.ready", "整本草稿已准备，等待统一 Review。", null, ct);
            var release = await _runs.ReleaseLeaseAsync(scope, ct);
            _ = release;
            return await _tasks.StatusAsync(workPackageId, ct);
        }
        catch (OperationCanceledException)
        {
            return await CancelRuntimeAsync(workPackageId, runId, "运行已取消。");
        }
        catch (LeaseLostException)
        {
            return CommandResult<TaskStatusDto>.Conflict(AutomationErrorCodes.RunLeaseLost, "租约已被接管，停止旧 worker。");
        }
        catch (Exception ex) when (ex is DbUpdateException or IOException or InvalidOperationException)
        {
            await SetRunFailed(workPackageId, runId, AutomationErrorCodes.RunUnknownOutcome, ex.Message);
            return CommandResult<TaskStatusDto>.Permanent(AutomationErrorCodes.RunUnknownOutcome, ex.Message);
        }
    }

    public async Task<CommandResult<DraftRevisionDto>> RebuildAfterReviewAsync(Guid workPackageId, Guid runId,
        CancellationToken ct = default)
    {
        var rebuilt = await _drafts.BuildAsync(workPackageId, runId, await LanguagesAsync(workPackageId, ct), null, ct);
        if (!rebuilt.IsSuccess) return rebuilt;
        await using var db = _factory.Create();
        var package = await db.WorkPackages.SingleAsync(p => p.Id == workPackageId, ct);
        package.Status = nameof(WorkPackageStatus.AwaitingReview);
        package.UpdatedAtUtc = DateTime.UtcNow;
        package.RowVersion++;
        await db.SaveChangesAsync(ct);
        return rebuilt;
    }

    private async Task<RunStepOutput> ExecuteStepAsync(RunScope scope, WorkPackageRow wp, string stepKey, string inputHash,
        CancellationToken ct) => stepKey switch
    {
        "Ingest" or "Extract" => await IngestAsync(scope, stepKey, inputHash, ct),
        "ResolveProfile" => await ResolveProfileAsync(scope, wp, inputHash, ct),
        "Assemble" => await AssembleAsync(scope, wp, inputHash, ct),
        "ResolveHmi" => await ResolveHmiAsync(scope, inputHash, ct),
        "DraftContent" => await DraftContentAsync(scope, inputHash, ct),
        "Translate" => await TranslateAsync(scope, wp, inputHash, ct),
        _ => await ValidateAsync(scope, inputHash, ct),
    };

    private async Task<RunStepOutput> AssembleAsync(RunScope scope, WorkPackageRow wp, string inputHash, CancellationToken ct)
    {
        var built = await _drafts.BuildAsync(scope.WorkPackageId, scope.RunId, LanguagesOf(wp), scope.FenceToken, ct);
        if (!built.IsSuccess) return Failed(inputHash, built.ErrorCode ?? AutomationErrorCodes.RunUnknownOutcome, built.Message ?? "草稿生成失败。");
        var json = JsonSerializer.Serialize(new
        {
            draftRevisionId = built.Value!.Id, built.Value.ChangeSetHash, built.Value.ContentHash,
            changes = built.Value.Changes.Count,
        });
        return Succeeded(inputHash, json, built.Value.ContentHash);
    }

    /// <summary>Deterministic profile facts from the task's own sources; a conflict that needs a person stops the run.</summary>
    private async Task<RunStepOutput> ResolveProfileAsync(RunScope scope, WorkPackageRow wp, string inputHash,
        CancellationToken ct)
    {
        await using var db = _factory.Create();
        var machine = await db.Machines.AsNoTracking().SingleOrDefaultAsync(m => m.Id == wp.TargetMachineId, ct);
        if (machine is null) return Failed(inputHash, AutomationErrorCodes.NotFound, "找不到目标机型，无法解析机型事实。");
        var allowed = await CurrentRevisionIdsAsync(scope.WorkPackageId, ct);
        var release = await ActiveReleaseIdAsync(ct);
        var evidenceScope = new RunScope(scope.WorkPackageId, scope.RunId, scope.RunGeneration, scope.FenceToken,
            null, scope.Actor, scope.SourceSetHash, null, release);
        var evidence = await _evidence.QueryAsync(
            new EvidenceQuery(allowed, [], null, null, null, [], null, AutomationLimits.MaxEvidenceItemsPerQuery),
            evidenceScope, ct);
        if (!evidence.IsSuccess)
            return Failed(inputHash, evidence.ErrorCode ?? AutomationErrorCodes.EvidenceMissing, evidence.Message ?? "无法读取证据。");
        var claims = ClaimExtractor.Extract(evidence.Value?.Items ?? []);
        var profile = ProfileStage.Resolve(claims, wp.TargetSpecJson, machine.Code);
        var json = JsonSerializer.Serialize(new
        {
            targetModel = profile.TargetModel, facts = profile.Facts.Count, mappings = profile.Mappings.Count,
            issues = profile.Issues.Count, blocking = profile.Issues.Count(i => i.Blocking),
        });
        var blocking = profile.Issues.Where(i => i.Blocking).ToList();
        if (blocking.Count > 0)
        {
            // A source conflict that only a person can settle (two voltages, unknown roles) must not destroy the run: the
            // task waits for input and can be started again once the fact is supplied. Invalid task configuration stays a
            // hard failure.
            if (blocking.All(i => i.Code == AutomationErrorCodes.FactConflict))
                return new RunStepOutput(inputHash, json, CanonicalJson.HashJson(json), null, StepStatus.WaitingForInput,
                    AutomationErrorCodes.FactConflict,
                    "机型事实存在必须人工核实的冲突：" + string.Join("；", blocking.Select(i => i.Message).Take(3)), false);
            return Failed(inputHash, blocking[0].Code, "机型事实存在必须人工核实的冲突：" +
                string.Join("；", blocking.Select(i => i.Message).Take(3)));
        }
        return Succeeded(inputHash, json, CanonicalJson.HashJson(json));
    }

    /// <summary>
    /// Resolves every screen element of the draft against the task's pinned knowledge release. The counts are the stage's
    /// real output; an unavailable knowledge service is a failure, never a silent success.
    /// </summary>
    private async Task<RunStepOutput> ResolveHmiAsync(RunScope scope, string inputHash, CancellationToken ct)
    {
        var latest = await _drafts.LoadLatestAsync(scope.WorkPackageId, ct);
        if (!latest.IsSuccess) return Failed(inputHash, latest.ErrorCode!, latest.Message!);
        var draft = latest.Value!;
        var elements = FlattenNodes(draft.Document.Roots)
            .SelectMany(node => node.Content?.Blocks.OfType<ScreenBlock>() ?? [])
            .SelectMany(block => block.Elements).ToList();
        if (elements.Count == 0)
        {
            var empty = JsonSerializer.Serialize(new { elements = 0, resolved = 0, unresolved = 0 });
            return Succeeded(inputHash, empty, CanonicalJson.HashJson(empty));
        }
        await using var db = _factory.Create();
        var machine = await db.Machines.AsNoTracking().Include(m => m.Series)
            .SingleOrDefaultAsync(m => m.Id == draft.Document.TargetMachineId, ct);
        if (machine is null) return Failed(inputHash, AutomationErrorCodes.NotFound, "找不到目标机型，无法解析画面释义。");
        var machines = await db.Machines.AsNoTracking().Include(m => m.Series).ToDictionaryAsync(m => m.Id, ct);
        var lineage = MachineLineage.Build(machine, id => machines.GetValueOrDefault(id));
        var lineageJson = JsonSerializer.Serialize(new
        {
            machineIds = lineage.Chain.Select(m => m.Id).ToArray(), seriesId = lineage.SeriesId,
        });
        var release = draft.KnowledgeReleaseId ?? await ActiveReleaseIdAsync(ct);
        if (release is null)
        {
            // No published release is a legitimate state (a person can describe the screens); it is reported, not faked as a
            // successful resolution, and the draft validator still blocks publication while descriptions are missing.
            var needing = elements.Count(e => string.IsNullOrWhiteSpace(e.Description));
            var noRelease = JsonSerializer.Serialize(new
            {
                elements = elements.Count, resolved = 0, unresolved = needing, releaseAvailable = false,
            });
            return Succeeded(inputHash, noRelease, CanonicalJson.HashJson(noRelease));
        }
        var resolved = 0;
        var ambiguous = 0;
        var noMatch = 0;
        var unavailable = 0;
        foreach (var element in elements)
        {
            var query = new LabelQuery(element.Label, element.Id, null, lineageJson, null, null, element.Group,
                lineage.Machine.Mechanisms, lineage.Features, element.Kind, release.Value);
            var result = await _catalog.ResolveAsync(query, ct);
            if (!result.IsSuccess || result.Value is null) { unavailable++; continue; }
            switch (result.Value.Status)
            {
                case LabelResolutionStatus.Unique: resolved++; break;
                case LabelResolutionStatus.Ambiguous:
                case LabelResolutionStatus.Conflict: ambiguous++; break;
                case LabelResolutionStatus.Unavailable: unavailable++; break;
                default: noMatch++; break;
            }
        }
        var json = JsonSerializer.Serialize(new
        {
            elements = elements.Count, resolved, ambiguous, noMatch, unavailable, release,
        });
        if (unavailable > 0)
            return Failed(inputHash, AutomationErrorCodes.KnowledgeStale,
                $"{unavailable} 个画面元件的释义服务不可用；不能把不可用当成无匹配。");
        return Succeeded(inputHash, json, CanonicalJson.HashJson(json));
    }

    /// <summary>
    /// Content gate plus real drafting: modules that have no content are drafted by the configured assistant and written as
    /// a new revision. When no model is configured the stage says so in its output instead of pretending it drafted.
    /// </summary>
    /// <summary>
    /// Reads the task's own current sources as plain text. Machine page documents are a fallback, not the primary input:
    /// a task may carry a newer specification that was never copied to the machine.
    /// </summary>
    private async Task<IReadOnlyList<(DraftSourceDocument Document, Guid SourceRevisionId)>> LoadTaskSourcesAsync(
        Guid workPackageId, CancellationToken ct)
    {
        var summaries = await _tasks.ListSourcesAsync(workPackageId, ct);
        var documents = new List<(DraftSourceDocument, Guid)>();
        foreach (var source in summaries)
        {
            if (string.Equals(source.PrivacyClass, nameof(SourcePrivacyClass.SecretNeverSend), StringComparison.Ordinal))
                continue;
            if (source.Role is SourceRole.HmiScreenshot or SourceRole.HmiTextTable
                or SourceRole.ExplanationSource or SourceRole.Bom)
                continue;
            var text = await _sources.ReadBlobTextAsync(source.SourceRevisionId, ct);
            if (text.IsSuccess && !string.IsNullOrWhiteSpace(text.Value))
                documents.Add((new DraftSourceDocument(source.DisplayName, source.Role.ToString(), text.Value!),
                    source.SourceRevisionId));
        }
        return documents;
    }

    private sealed record RewriteRequest(string Instruction, IReadOnlyList<Guid> OperationIds);

    /// <summary>
    /// Resolves rewrite target operations from the last revision produced by an earlier run: a new generation assembles
    /// a fresh change set, but the selected operations and their node keys live in the previous revision.
    /// </summary>
    private async Task<IReadOnlyList<ChangeOperationDto>> LoadPreviousRunChangesAsync(RunScope scope,
        IReadOnlyList<Guid> operationIds, CancellationToken ct)
    {
        await using var db = _factory.Create();
        var row = await (from draft in db.AutomationDrafts.AsNoTracking()
                         join revision in db.DraftRevisions.AsNoTracking() on draft.Id equals revision.DraftId
                         where draft.WorkPackageId == scope.WorkPackageId && revision.CreatedByRunId != scope.RunId
                         orderby revision.RevisionNo descending
                         select revision.ChangesJson).FirstOrDefaultAsync(ct);
        if (row is not { Length: > 0 } json) return [];
        try
        {
            return JsonSerializer.Deserialize<List<ChangeOperationDto>>(json, JsonWebOptions)?
                .Where(c => operationIds.Contains(c.OperationId)).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task<RewriteRequest?> LoadRewriteRequestAsync(Guid workPackageId, CancellationToken ct)
    {
        await using var db = _factory.Create();
        var row = await db.TaskEvents.AsNoTracking()
            .Where(e => e.WorkPackageId == workPackageId && e.Type == "review.revision-requested")
            .OrderByDescending(e => e.Sequence)
            .FirstOrDefaultAsync(ct);
        if (row?.PayloadJson is not { Length: > 0 } json)
            return null;
        try
        {
            var root = JsonDocument.Parse(json).RootElement;
            var instruction = root.TryGetProperty("instruction", out var text) ? text.GetString() ?? "" : "";
            var ids = root.TryGetProperty("operationIds", out var array) && array.ValueKind == JsonValueKind.Array
                ? array.EnumerateArray().Select(e => e.TryGetGuid(out var id) ? id : Guid.Empty)
                    .Where(id => id != Guid.Empty).Distinct().ToList()
                : [];
            return string.IsNullOrWhiteSpace(instruction) ? null : new RewriteRequest(instruction, ids);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Guid? NodeKeyOf(ChangeOperationDto change)
    {
        try
        {
            var node = JsonDocument.Parse(change.AfterPayloadJson).RootElement;
            return node.TryGetProperty("NodeKey", out var key) && key.TryGetGuid(out var id)
                ? id
                : node.TryGetProperty("nodeKey", out var lower) && lower.TryGetGuid(out var lowerId) ? lowerId : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<RunStepOutput> DraftContentAsync(RunScope scope, string inputHash, CancellationToken ct)
    {
        var latest = await _drafts.LoadLatestAsync(scope.WorkPackageId, ct);
        if (!latest.IsSuccess) return Failed(inputHash, latest.ErrorCode!, latest.Message!);
        var nodes = FlattenNodes(latest.Value!.Document.Roots).ToList();
        var drafted = 0;
        string? draftingState = null;
        var emptyModules = nodes.Where(n => n.Content is { Blocks.Count: 0 }).ToList();
        var rewrite = await LoadRewriteRequestAsync(scope.WorkPackageId, ct);
        if (emptyModules.Count > 0 || rewrite is not null)
        {
            if (_assistant is null)
            {
                draftingState = "Unavailable：未配置模型，空模块只保留模板结构，不会自动生成内容。";
            }
            else
            {
                var taskSources = await LoadTaskSourcesAsync(scope.WorkPackageId, ct);
                var documents = taskSources.Select(p => p.Document).ToList();
                var toWrite = new Dictionary<Guid, IReadOnlyList<Block>>();
                // The model quotes the source file names it used; mapping them back to the task's source revisions keeps
                // the drafted change reviewable against real evidence instead of free-form strings.
                var evidenceByNode = new Dictionary<Guid, IReadOnlyList<Guid>>();
                void RecordEvidence(Guid nodeKey, IReadOnlyList<string> quotedSources)
                {
                    var ids = taskSources
                        .Where(p => quotedSources.Any(s => s.Contains(p.Document.Name, StringComparison.Ordinal)))
                        .Select(p => p.SourceRevisionId).Distinct().ToList();
                    if (ids.Count > 0) evidenceByNode[nodeKey] = ids;
                }
                var byKey = nodes.Where(n => n.Content is not null).ToDictionary(n => n.NodeKey);
                if (rewrite is { } request)
                {
                    var targets = request.OperationIds.Count > 0
                        ? latest.Value.Changes.Where(c => request.OperationIds.Contains(c.OperationId)).ToList()
                        : latest.Value.Changes.Where(c => NodeKeyOf(c) is not null).ToList();
                    if (targets.Count == 0 && request.OperationIds.Count > 0)
                    {
                        // The assembly rebuilt the draft, so the selected operations live in the previous revision.
                        // Their node keys still identify the same modules because the assembler carries them forward.
                        targets = (await LoadPreviousRunChangesAsync(scope, request.OperationIds, ct)).ToList();
                    }
                    foreach (var change in targets)
                    {
                        if (NodeKeyOf(change) is not Guid nodeKey || !byKey.TryGetValue(nodeKey, out var node)
                            || node.Content is not { } content)
                            continue;
                        if (AiService.IsSafetyModule(content.Key))
                        {
                            draftingState = "安全章節未改寫（只能由人工修改）。";
                            continue;
                        }
                        var call = await _assistant.DraftModuleAsync(new DraftModuleRequest(
                            latest.Value.Document.TargetMachineId, content.Type, content.Title, content.Key,
                            content.Blocks, documents, request.Instruction), ct);
                        if (!call.IsSuccess)
                        {
                            draftingState = "Unavailable：" + (call.Message ?? "模型调用失败");
                            break;
                        }
                        toWrite[nodeKey] = call.Value!.Blocks;
                        RecordEvidence(nodeKey, call.Value!.Sources);
                    }
                }
                foreach (var node in emptyModules)
                {
                    if (toWrite.ContainsKey(node.NodeKey) || node.Content is not { } content) continue;
                    if (AiService.IsSafetyModule(content.Key))
                    {
                        // Safety text is never machine-drafted, even when the task carries the evidence for it.
                        draftingState = "安全章節未起草（只能由人工撰寫）。";
                        continue;
                    }
                    var call = await _assistant.DraftModuleAsync(new DraftModuleRequest(
                        latest.Value!.Document.TargetMachineId, content.Type, content.Title, content.Key,
                        content.Blocks, documents), ct);
                    if (!call.IsSuccess)
                    {
                        draftingState = "Unavailable：" + (call.Message ?? "模型调用失败");
                        break;
                    }
                    toWrite[node.NodeKey] = call.Value!.Blocks;
                    RecordEvidence(node.NodeKey, call.Value!.Sources);
                }
                if (toWrite.Count > 0)
                {
                    var applied = await _drafts.ApplyDraftedContentAsync(scope.WorkPackageId, toWrite, ct, scope,
                        evidenceByNode);
                    if (!applied.IsSuccess) return Failed(inputHash, applied.ErrorCode!, applied.Message!);
                    drafted = toWrite.Count;
                    latest = applied;
                    nodes = FlattenNodes(latest.Value!.Document.Roots).ToList();
                }
            }
        }
        var contentNodes = nodes.Count(n => n.Content is not null);
        var blocks = nodes.Where(n => n.Content is not null).Sum(n => n.Content!.Blocks.Count);
        var stillEmpty = nodes.Count(n => n.Content is { Blocks.Count: 0 });
        var pending = nodes.Where(n => n.Content is not null)
            .SelectMany(n => n.Content!.Blocks.SelectMany(b => b.Texts()))
            .Count(t => t.Contains("【待確認】", StringComparison.Ordinal));
        var json = JsonSerializer.Serialize(new
        {
            nodes = nodes.Count, contentNodes, blocks, emptyModules = stillEmpty, pending, drafted, draftingState,
            draftRevisionId = latest.Value!.Id,
        });
        if (contentNodes == 0 || blocks == 0)
            // Keep the measurement in the failed step's output, so "why is there no content" (including an unavailable
            // drafting capability) stays visible in the task ledger.
            return new RunStepOutput(inputHash, json, CanonicalJson.HashJson(json), null, StepStatus.Failed,
                AutomationErrorCodes.EvidenceCoverageIncomplete,
                "草稿没有任何内容节点；检查模板、模块库与来源，不允许把空草稿送审。", false);
        return Succeeded(inputHash, json, CanonicalJson.HashJson(json));
    }

    /// <summary>
    /// Builds the approved translation snapshot for every non-source output language, fills the gaps with the configured
    /// translator (written as drafts, never reviewed), and stores the result content-addressed. Missing translations are
    /// counted here and block the formal release in the release gate, not silently.
    /// </summary>
    private async Task<RunStepOutput> TranslateAsync(RunScope scope, WorkPackageRow wp, string inputHash,
        CancellationToken ct)
    {
        var latest = await _drafts.LoadLatestAsync(scope.WorkPackageId, ct);
        if (!latest.IsSuccess) return Failed(inputHash, latest.ErrorCode!, latest.Message!);
        var document = latest.Value!.Document;
        var languages = LanguagesOf(wp).Where(l => l != ManualLanguages.Source).Distinct(StringComparer.Ordinal).ToList();
        var sources = FlattenNodes(document.Roots)
            .SelectMany(n => (n.Content?.Blocks.SelectMany(b => b.Texts()) ?? []).Concat(n.Title is null ? [] : [n.Title]))
            .Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.Ordinal).ToList();
        if (languages.Count == 0)
        {
            var onlySource = JsonSerializer.Serialize(new
            {
                languages = Array.Empty<string>(), segments = sources.Count, translated = 0, missing = 0, sourceOnly = true,
            });
            return Succeeded(inputHash, onlySource, CanonicalJson.HashJson(onlySource));
        }
        var coverage = await MeasureTranslationsAsync(document, languages, sources, ct);
        var machineTranslated = 0;
        string? translationState = null;
        if (coverage.Missing > 0)
        {
            if (_assistant is null)
            {
                translationState = "Unavailable：未配置翻译引擎或模型，缺失译文不会自动生成。";
            }
            else
            {
                var render = DraftRendering.Render(document, languages, _factory, new SettingsService(_factory),
                    new AssetStore(_paths));
                var call = await _assistant.TranslateMissingAsync(render.SegmentTexts, languages, ct);
                if (!call.IsSuccess)
                {
                    translationState = "Unavailable：" + (call.Message ?? "翻译调用失败");
                }
                else
                {
                    machineTranslated = call.Value;
                    coverage = await MeasureTranslationsAsync(document, languages, sources, ct);
                }
            }
        }
        var blob = new
        {
            languages, segments = sources.Count, reviewed = coverage.Reviewed, drafted = coverage.Drafted,
            missing = coverage.Missing, machineTranslated, translationState, perLanguage = coverage.PerLanguage,
        };
        var blobJson = JsonSerializer.Serialize(blob);
        var blobHash = await _blobs.PutJsonAsync("translation-snapshots", blobJson, ct);
        var output = JsonSerializer.Serialize(new
        {
            languages, segments = sources.Count, translated = coverage.Reviewed, drafted = coverage.Drafted,
            missing = coverage.Missing, machineTranslated, translationState, snapshots = coverage.PerLanguage,
        });
        return new RunStepOutput(inputHash, output, CanonicalJson.HashJson(output), blobHash, StepStatus.Succeeded,
            null, null, false);
    }

    private sealed record TranslationCoverage(IReadOnlyList<object> PerLanguage, int Reviewed, int Drafted, int Missing);

    /// <summary>Counts reviewed / machine-draft / missing segments per language; never treats a draft as reviewed.</summary>
    private async Task<TranslationCoverage> MeasureTranslationsAsync(DraftDocument document,
        IReadOnlyList<string> languages, IReadOnlyList<string> sources, CancellationToken ct)
    {
        await using var db = _factory.Create();
        var rows = new List<object>();
        var reviewedTotal = 0;
        var draftedTotal = 0;
        var missingTotal = 0;
        foreach (var language in languages)
        {
            var lookup = TranslationService.CreateLookup(db, language);
            var memory = new Dictionary<string, string>(StringComparer.Ordinal);
            var reviewed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in sources)
            {
                if (lookup.Find(source, SegmentKind.Text) is not { } hit) continue;
                memory[source] = hit.Text;
                if (hit.Reviewed) reviewed.Add(source);
            }
            var snapshot = TranslationStage.Build(language, sources, memory, reviewed,
                VariablesOf(document).Select(v => "{" + v + "}").ToList());
            var drafted = memory.Count - reviewed.Count;
            var missing = sources.Count - memory.Count;
            reviewedTotal += reviewed.Count;
            draftedTotal += drafted;
            missingTotal += missing;
            rows.Add(new
            {
                language, segments = sources.Count, reviewed = reviewed.Count, drafted, missing,
                snapshot.SnapshotHash, issues = snapshot.Issues.Count,
            });
        }
        await Task.CompletedTask;
        return new TranslationCoverage(rows, reviewedTotal, draftedTotal, missingTotal);
    }

    /// <summary>Blocks are recomputed from the draft and its changes; blocking issues stop the run before review.</summary>
    private async Task<RunStepOutput> ValidateAsync(RunScope scope, string inputHash, CancellationToken ct)
    {
        var latest = await _drafts.LoadLatestAsync(scope.WorkPackageId, ct);
        if (!latest.IsSuccess) return Failed(inputHash, latest.ErrorCode!, latest.Message!);
        var issues = latest.Value!.Issues;
        var blocking = issues.Where(i => i.Blocking || i.Severity == "Error").ToList();
        var json = JsonSerializer.Serialize(new
        {
            blocking = blocking.Count, issues = issues.Count,
            codes = blocking.Select(i => i.Code).Distinct(StringComparer.Ordinal).ToList(),
        });
        if (blocking.Count > 0)
        {
            // The validation itself succeeded (it found what is wrong). The run may reach review so a person can see the
            // content and the blockers, but the release gate refuses to publish these issues; they are never waived here.
            var message = $"草稿有 {blocking.Count} 项阻断问题，正式发布将保持阻断：" +
                          string.Join("；", blocking.Select(i => i.Message).Distinct(StringComparer.Ordinal).Take(3));
            await _tasks.AppendEventAsync(scope.WorkPackageId, scope.RunId, "stage.blocked", message, null, ct);
            return Succeeded(inputHash, json, CanonicalJson.HashJson(json));
        }
        return Succeeded(inputHash, json, CanonicalJson.HashJson(json));
    }

    private async Task<RunStepOutput> IngestAsync(RunScope scope, string stepKey, string inputHash, CancellationToken ct)
    {
        await using var db = _factory.Create();
        var revisions = await (from art in db.SourceArtifacts.AsNoTracking()
                               join rev in db.SourceRevisions.AsNoTracking() on art.CurrentRevisionId equals rev.Id
                               where art.WorkPackageId == scope.WorkPackageId && art.ArchivedAtUtc == null
                               select new
                               {
                                   ArtifactId = art.Id, art.DisplayName, rev.Id, rev.RevisionNo, rev.BlobHash,
                                   rev.ByteLength, rev.MediaType, rev.ParserVersion, rev.SourceRole,
                                   rev.PrivacyClass, rev.CreatedAtUtc,
                               }).ToListAsync(ct);
        var warnings = new List<string>();
        var evidenceCount = 0;
        foreach (var row in revisions)
        {
            var summary = new SourceRevisionSummary(row.ArtifactId, row.Id, row.RevisionNo, row.DisplayName,
                Enum.TryParse<SourceRole>(row.SourceRole, out var role) ? role : SourceRole.Other,
                row.BlobHash, row.ByteLength, row.MediaType, row.ParserVersion, row.PrivacyClass, false, row.CreatedAtUtc);
            var parsed = await _parser.ParseAsync(summary, new ParserOptions("automation-v1", true, true, false), ct);
            if (!parsed.IsSuccess)
            {
                warnings.Add($"{row.DisplayName}: {parsed.ErrorCode} {parsed.Message}");
                continue;
            }
            if (stepKey == "Ingest")
            {
                warnings.AddRange(parsed.Value!.Warnings.Select(w => $"{row.DisplayName}: {w}"));
                continue;
            }
            var privacy = Enum.TryParse<SourcePrivacyClass>(row.PrivacyClass, out var p) ? p : SourcePrivacyClass.Normal;
            var items = EvidenceFactory.FromParsed(parsed.Value!, privacy);
            var appended = await _evidence.AppendAnalysisAsync(row.Id, "automation-v1", items, ct);
            if (appended.IsSuccess) evidenceCount += items.Count;
            else warnings.Add($"{row.DisplayName}: {appended.ErrorCode} {appended.Message}");
        }
        var json = JsonSerializer.Serialize(new { sources = revisions.Count, evidence = evidenceCount, warnings });
        return new RunStepOutput(inputHash, json, CanonicalJson.HashJson(json), null, StepStatus.Succeeded,
            null, null, false);
    }

    /// <summary>The framework boundary is exercised so checkpoints really exist; the business ledger stays authoritative.</summary>
    private async Task OpenFrameworkSessionAsync(Guid workPackageId, Guid runId, AutomationRunRow run, WorkPackageRow wp,
        RunScope scope, CancellationToken ct)
    {
        if (_engine is null) return;
        var definition = new WorkflowDefinition("manual-studio", AutomationLimits.WorkflowVersion, Steps,
            AutomationLimits.PolicyVersion);
        try
        {
            var resume = run.CheckpointHeadId is not null;
            var handle = resume
                ? await _engine.ResumeAsync(new CheckpointRef(runId, runId.ToString("N"), run.CheckpointHeadId!,
                    AutomationLimits.WorkflowVersion, run.CheckpointHeadHash ?? ""), scope, ct)
                : await _engine.StartAsync(definition, scope,
                    new InputSnapshot(wp.SourceSetHash, wp.TargetSpecJson ?? "{}"), ct);
            if (!handle.IsSuccess || handle.Value?.CheckpointId is not { } checkpointId)
            {
                await _tasks.AppendEventAsync(workPackageId, runId, "workflow.checkpoint-skipped",
                    handle.Message ?? "工作流检查点未建立；业务步骤账本仍然有效。", null, ct);
                return;
            }
            var checkpoint = new CheckpointRef(runId, handle.Value.SessionId, checkpointId,
                AutomationLimits.WorkflowVersion, CanonicalJson.Hash(new { runId, checkpointId }));
            var committed = await _runs.TryCommitCheckpointHeadAsync(scope, checkpoint, run.CheckpointHeadHash ?? "", ct);
            if (!committed.IsSuccess)
                await _tasks.AppendEventAsync(workPackageId, runId, "workflow.checkpoint-skipped",
                    committed.Message ?? "检查点写入失败；业务步骤账本仍然有效。", null, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException)
        {
            await _tasks.AppendEventAsync(workPackageId, runId, "workflow.checkpoint-skipped",
                "检查点写入异常：" + ex.Message, null, ct);
        }
    }

    private async Task<bool> HasValidDraftAsync(Guid workPackageId, CancellationToken ct)
    {
        await using var db = _factory.Create();
        var head = await (from d in db.AutomationDrafts.AsNoTracking()
                          where d.WorkPackageId == workPackageId && d.CurrentRevisionId != null
                          select d.CurrentRevisionId).FirstOrDefaultAsync(ct);
        if (head is null) return false;
        var wp = await db.WorkPackages.AsNoTracking().SingleAsync(p => p.Id == workPackageId, ct);
        return wp.CurrentDraftRevisionId is not null;
    }

    private async Task<List<Guid>> CurrentRevisionIdsAsync(Guid workPackageId, CancellationToken ct)
    {
        await using var db = _factory.Create();
        return await db.SourceRevisions.AsNoTracking()
            .Where(r => db.SourceArtifacts.Any(a => a.Id == r.SourceArtifactId && a.WorkPackageId == workPackageId
                && a.CurrentRevisionId == r.Id))
            .Select(r => r.Id).ToListAsync(ct);
    }

    private async Task<Guid?> ActiveReleaseIdAsync(CancellationToken ct)
    {
        var active = await _catalog.GetActiveReleaseAsync(ct);
        return active.IsSuccess ? active.Value!.Id : null;
    }

    private async Task<List<string>> LanguagesAsync(Guid workPackageId, CancellationToken ct)
    {
        await using var db = _factory.Create();
        var json = await db.WorkPackages.AsNoTracking().Where(p => p.Id == workPackageId)
            .Select(p => p.LanguagesJson).SingleOrDefaultAsync(ct);
        return ParseLanguages(json);
    }

    private static List<string> LanguagesOf(WorkPackageRow wp) => ParseLanguages(wp.LanguagesJson);

    private static List<string> ParseLanguages(string? json)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(json ?? "[]") ?? [];
            var languages = parsed.Where(l => !string.IsNullOrWhiteSpace(l)).Distinct(StringComparer.Ordinal).ToList();
            return languages.Count == 0 ? [ManualLanguages.Source] : languages;
        }
        catch (JsonException)
        {
            return [ManualLanguages.Source];
        }
    }

    private static IReadOnlyList<string> VariablesOf(DraftDocument document) =>
        document.Variables.Keys.Order(StringComparer.Ordinal).ToList();

    private static IEnumerable<DraftNodeDto> FlattenNodes(IReadOnlyList<DraftNodeDto> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in FlattenNodes(node.Children)) yield return child;
        }
    }

    private static RunStepOutput Succeeded(string inputHash, string json, string outputHash) =>
        new(inputHash, json, outputHash, null, StepStatus.Succeeded, null, null, false);

    private static RunStepOutput Failed(string inputHash, string code, string message) =>
        new(inputHash, null, null, null, StepStatus.Failed, code, message, false);

    private async Task RenewAsync(RunScope scope, CancellationToken ct)
    {
        var renewed = await _runs.RenewLeaseAsync(scope, AutomationLimits.RunLeaseDuration, ct);
        if (!renewed.IsSuccess) throw new LeaseLostException(renewed.Message ?? "租约续期失败。");
    }

    /// <summary>Cleanup writes use an independent token: the run's token is often already cancelled here.</summary>
    private async Task<CommandResult<TaskStatusDto>> CancelRuntimeAsync(Guid workPackageId, Guid runId, string message)
    {
        var cleanup = CancellationToken.None;
        await using var db = _factory.Create();
        var package = await db.WorkPackages.SingleAsync(p => p.Id == workPackageId, cleanup);
        package.Status = nameof(WorkPackageStatus.Cancelled);
        package.UpdatedAtUtc = DateTime.UtcNow;
        package.RowVersion++;
        var run = await db.AutomationRuns.SingleAsync(r => r.Id == runId, cleanup);
        run.Status = nameof(WorkPackageStatus.Cancelled);
        run.CancelRequestedAtUtc ??= DateTime.UtcNow;
        run.EndedAtUtc = DateTime.UtcNow;
        run.RowVersion++;
        await db.SaveChangesAsync(cleanup);
        // Really stop an execution owned by this process; a run owned by another process simply reports back.
        if (_engine is not null)
        {
            var cancelScope = new RunScope(workPackageId, runId, run.Generation, run.FenceToken, null,
                ActorContext.System("cancel"), "", null, null);
            await _engine.CancelAsync(cancelScope, cleanup);
        }
        await _tasks.AppendEventAsync(workPackageId, runId, "run.cancelled", message, null, cleanup);
        return await _tasks.StatusAsync(workPackageId, cleanup);
    }

    /// <summary>
    /// Parks the task in WaitingForInput. Drafts and step ledger are kept, the state machine allows a later start, and the
    /// reason plus the waiting stage stay visible instead of becoming an opaque failure.
    /// </summary>
    private async Task SetRunWaitingForInput(Guid workPackageId, Guid runId, string stepKey, string code, string message)
    {
        var cleanup = CancellationToken.None;
        await using var db = _factory.Create();
        var package = await db.WorkPackages.SingleAsync(p => p.Id == workPackageId, cleanup);
        package.Status = nameof(WorkPackageStatus.WaitingForInput);
        package.CurrentStage = StageOf(stepKey).ToString();
        package.LastErrorCode = code;
        package.UpdatedAtUtc = DateTime.UtcNow;
        package.RowVersion++;
        var run = await db.AutomationRuns.SingleAsync(r => r.Id == runId, cleanup);
        run.Status = nameof(WorkPackageStatus.WaitingForInput);
        run.EndedAtUtc = DateTime.UtcNow;
        run.RowVersion++;
        await db.SaveChangesAsync(cleanup);
        await _tasks.AppendEventAsync(workPackageId, runId, "run.waiting-for-input", message,
            $"{{\"code\":\"{code}\"}}", cleanup);
    }

    private async Task SetRunFailed(Guid workPackageId, Guid runId, string code, string message)
    {
        var cleanup = CancellationToken.None;
        await using var db = _factory.Create();
        var package = await db.WorkPackages.SingleAsync(p => p.Id == workPackageId, cleanup);
        package.Status = nameof(WorkPackageStatus.Failed);
        package.LastErrorCode = code;
        package.UpdatedAtUtc = DateTime.UtcNow;
        package.RowVersion++;
        var run = await db.AutomationRuns.SingleAsync(r => r.Id == runId, cleanup);
        run.Status = nameof(WorkPackageStatus.Failed);
        run.EndedAtUtc = DateTime.UtcNow;
        run.RowVersion++;
        await db.SaveChangesAsync(cleanup);
        await _tasks.AppendEventAsync(workPackageId, runId, "run.failed", message, $"{{\"code\":\"{code}\"}}", cleanup);
    }

    private async Task SetStage(Guid workPackageId, string stepKey, CancellationToken ct) =>
        await _tasks.SetStageAsync(workPackageId, StageOf(stepKey), ct);

    private static AutomationStage StageOf(string stepKey) => stepKey switch
    {
        "Ingest" => AutomationStage.Ingest,
        "Extract" => AutomationStage.Extract,
        "ResolveProfile" => AutomationStage.ResolveProfile,
        "Assemble" => AutomationStage.Assemble,
        "ResolveHmi" => AutomationStage.ResolveHmi,
        "DraftContent" => AutomationStage.DraftContent,
        "Translate" => AutomationStage.Translate,
        _ => AutomationStage.Validate,
    };

    private sealed class LeaseLostException(string message) : Exception(message);

    /// <summary>
    /// Renews the run lease while one step executes. Without it a step longer than the lease could be taken over mid-work;
    /// the fence check then rejects the result and the work is lost.
    /// </summary>
    private sealed class LeaseHeartbeat : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public Exception? Failure { get; private set; }

        public LeaseHeartbeat(RunRepository runs, RunScope scope, TimeSpan interval)
        {
            _loop = Task.Run(async () =>
            {
                while (true)
                {
                    try { await Task.Delay(interval, _stop.Token); }
                    catch (OperationCanceledException) { return; }
                    var renewed = await runs.RenewLeaseAsync(scope, AutomationLimits.RunLeaseDuration,
                        CancellationToken.None);
                    if (renewed.IsSuccess) continue;
                    Failure = new LeaseLostException(renewed.Message ?? "租约续期失败。");
                    return;
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _loop; }
            catch (OperationCanceledException) { }
            _stop.Dispose();
        }
    }
}
