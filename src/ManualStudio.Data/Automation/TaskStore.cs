using System.Text.Json;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Automation;

/// <summary>Work package lifecycle and durable task events. Every write uses an expected RowVersion.</summary>
public sealed class TaskStore(DataContextFactory factory)
{
    public async Task<OutputRoot> EnsureOutputRootAsync(string name, string authorizedPath, CancellationToken ct = default)
    {
        Directory.CreateDirectory(authorizedPath);
        var full = Path.GetFullPath(authorizedPath);
        await using var db = factory.Create();
        var existing = await db.OutputRoots.AsNoTracking().FirstOrDefaultAsync(r => r.AuthorizedPath == full, ct);
        if (existing is not null) return new OutputRoot(existing.Id, existing.Name, existing.AuthorizedPath);
        var row = new OutputRootRow { Name = name, AuthorizedPath = full };
        db.OutputRoots.Add(row);
        await db.SaveChangesAsync(ct);
        return new OutputRoot(row.Id, row.Name, row.AuthorizedPath);
    }

    public async Task<CommandResult<WorkPackageSummary>> CreateTaskAsync(CreateTaskCommand command, ActorContext actor,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
            return CommandResult<WorkPackageSummary>.Rejected(AutomationErrorCodes.SourceInvalid, "任务名称不能为空。");
        if (command.Languages.Count == 0)
            return CommandResult<WorkPackageSummary>.Rejected(AutomationErrorCodes.SourceInvalid, "至少选择一种输出语言。");

        await using var db = factory.Create();
        if (!await db.Machines.AnyAsync(m => m.Id == command.TargetMachineId, ct))
            return CommandResult<WorkPackageSummary>.Rejected(AutomationErrorCodes.NotFound, "找不到目标机型。");
        if (!await db.OutputRoots.AnyAsync(r => r.Id == command.OutputRootId, ct))
            return CommandResult<WorkPackageSummary>.Rejected(AutomationErrorCodes.NotFound, "找不到输出根目录配置。");

        var row = new WorkPackageRow
        {
            Name = command.Name.Trim(),
            TargetMachineId = command.TargetMachineId,
            TargetSpecJson = command.TargetProfileJson ?? "{}",
            LanguagesJson = JsonSerializer.Serialize(command.Languages),
            TemplateId = command.TemplateId,
            OutputRootId = command.OutputRootId,
            DataPolicyJson = command.DataPolicyJson,
            SourceSetHash = EmptySourceSetHash(),
            Status = nameof(WorkPackageStatus.Created),
            CurrentStage = nameof(AutomationStage.Ingest),
        };
        db.WorkPackages.Add(row);
        await db.SaveChangesAsync(ct);
        await AppendEventAsync(db, row.Id, Guid.Empty, "task.created", $"任务「{row.Name}」已建立", null, ct);
        await db.SaveChangesAsync(ct);
        return CommandResult<WorkPackageSummary>.Ok(await SummaryAsync(db, row.Id, ct));
    }

    public async Task<CommandResult<RunHandle>> StartFirstRunAsync(Guid workPackageId, long expectedRowVersion,
        ActorContext actor, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wp = await db.WorkPackages.SingleOrDefaultAsync(p => p.Id == workPackageId, ct);
        if (wp is null) return CommandResult<RunHandle>.Rejected(AutomationErrorCodes.NotFound, "找不到任务。");
        if (wp.RowVersion != expectedRowVersion)
            return CommandResult<RunHandle>.Conflict(AutomationErrorCodes.ReviewConflict, "任务已被修改，请刷新。", wp.RowVersion);
        if (!Enum.TryParse<WorkPackageStatus>(wp.Status, out var status))
            return CommandResult<RunHandle>.Rejected(AutomationErrorCodes.SourceInvalid, "任务状态无效。");
        if (status is not (WorkPackageStatus.Created or WorkPackageStatus.Paused or WorkPackageStatus.Failed
            or WorkPackageStatus.WaitingForInput or WorkPackageStatus.Completed or WorkPackageStatus.RecoveryRequired))
            return CommandResult<RunHandle>.Rejected(AutomationErrorCodes.ReviewBlocked, $"当前状态 {status} 不能开始运行。");

        var generation = wp.RunGeneration + 1;
        var run = new AutomationRunRow
        {
            WorkPackageId = wp.Id,
            Generation = generation,
            WorkflowDefinitionVersion = AutomationLimits.WorkflowVersion,
            PolicyVersion = AutomationLimits.PolicyVersion,
            Status = nameof(WorkPackageStatus.Running),
        };
        db.AutomationRuns.Add(run);
        wp.CurrentRunId = run.Id;
        wp.RunGeneration = generation;
        wp.Status = nameof(WorkPackageStatus.Running);
        wp.UpdatedAtUtc = DateTime.UtcNow;
        wp.RowVersion++;
        await db.SaveChangesAsync(ct);
        await AppendEventAsync(db, wp.Id, run.Id, "run.started", $"第 {generation} 次生成已开始", null, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return CommandResult<RunHandle>.Ok(new RunHandle(wp.Id, run.Id, generation, run.FenceToken, WorkPackageStatus.Running));
    }

    /// <summary>
    /// Starts the next generation from a task that is under review (or paused/failed). A rewrite request must really start
    /// the next round; leaving the task parked on AwaitingReview with a stale package was a dead end.
    /// </summary>
    public async Task<CommandResult<RunHandle>> StartNextRunAsync(Guid workPackageId, string reason, ActorContext actor,
        IReadOnlyList<Guid>? rewriteOperations = null, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wp = await db.WorkPackages.SingleOrDefaultAsync(p => p.Id == workPackageId, ct);
        if (wp is null) return CommandResult<RunHandle>.Rejected(AutomationErrorCodes.NotFound, "找不到任务。");
        if (!Enum.TryParse<WorkPackageStatus>(wp.Status, out var status))
            return CommandResult<RunHandle>.Rejected(AutomationErrorCodes.SourceInvalid, "任务状态无效。");
        if (!WorkflowStateMachine.CanTransition(status, WorkPackageStatus.Running))
            return CommandResult<RunHandle>.Rejected(AutomationErrorCodes.ReviewBlocked,
                $"当前状态 {status} 不能开始下一轮生成。");
        var generation = wp.RunGeneration + 1;
        var run = new AutomationRunRow
        {
            WorkPackageId = wp.Id,
            Generation = generation,
            WorkflowDefinitionVersion = AutomationLimits.WorkflowVersion,
            PolicyVersion = AutomationLimits.PolicyVersion,
            Status = nameof(WorkPackageStatus.Running),
        };
        db.AutomationRuns.Add(run);
        wp.CurrentRunId = run.Id;
        wp.RunGeneration = generation;
        wp.Status = nameof(WorkPackageStatus.Running);
        wp.CurrentStage = nameof(AutomationStage.Ingest);
        wp.LastErrorCode = null;
        wp.UpdatedAtUtc = DateTime.UtcNow;
        wp.RowVersion++;
        await db.SaveChangesAsync(ct);
        // The sequence is computed from the stored events, so each append needs its own save before the next one.
        await AppendEventAsync(db, wp.Id, run.Id, "run.started", $"第 {generation} 次生成已开始", null, ct);
        await db.SaveChangesAsync(ct);
        if (!string.IsNullOrWhiteSpace(reason))
        {
            // The payload is the run's input, not just a log line: the drafting stage reads the instruction and the
            // selected operations from here.
            var payload = JsonSerializer.Serialize(new { instruction = reason, operationIds = rewriteOperations ?? [] });
            await AppendEventAsync(db, wp.Id, run.Id, "review.revision-requested", reason, payload, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return CommandResult<RunHandle>.Ok(new RunHandle(wp.Id, run.Id, generation, run.FenceToken,
            WorkPackageStatus.Running));
    }

    public async Task<CommandResult<WorkPackageSummary>> SetStageAsync(Guid workPackageId, AutomationStage stage,
        CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var affected = await db.WorkPackages.Where(p => p.Id == workPackageId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.CurrentStage, stage.ToString())
                .SetProperty(p => p.UpdatedAtUtc, DateTime.UtcNow)
                .SetProperty(p => p.RowVersion, p => p.RowVersion + 1), ct);
        return affected == 1
            ? CommandResult<WorkPackageSummary>.Ok(await SummaryAsync(db, workPackageId, ct))
            : CommandResult<WorkPackageSummary>.Rejected(AutomationErrorCodes.NotFound, "找不到任务。");
    }

    public async Task<CommandResult<WorkPackageSummary>> SetSourceSetHashAsync(Guid workPackageId, string sourceSetHash,
        CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var affected = await db.WorkPackages.Where(p => p.Id == workPackageId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.SourceSetHash, sourceSetHash)
                .SetProperty(p => p.UpdatedAtUtc, DateTime.UtcNow)
                .SetProperty(p => p.RowVersion, p => p.RowVersion + 1), ct);
        return affected == 1
            ? CommandResult<WorkPackageSummary>.Ok(await SummaryAsync(db, workPackageId, ct))
            : CommandResult<WorkPackageSummary>.Rejected(AutomationErrorCodes.NotFound, "找不到任务。");
    }

    public async Task<CommandResult<TaskStatusDto>> CancelAsync(Guid workPackageId, string reason, ActorContext actor,
        CancellationToken ct = default)
    {
        await using var db = factory.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var wp = await db.WorkPackages.SingleOrDefaultAsync(p => p.Id == workPackageId, ct);
        if (wp is null) return CommandResult<TaskStatusDto>.Rejected(AutomationErrorCodes.NotFound, "找不到任务。");
        if (Enum.TryParse<WorkPackageStatus>(wp.Status, out var status))
        {
            if (status is WorkPackageStatus.Completed)
                return CommandResult<TaskStatusDto>.Rejected(AutomationErrorCodes.ReviewBlocked, "已完成任务不能取消。");
            if (status is not (WorkPackageStatus.Cancelled or WorkPackageStatus.Publishing or WorkPackageStatus.RecoveryRequired))
            {
                wp.Status = nameof(WorkPackageStatus.Cancelled);
                wp.UpdatedAtUtc = DateTime.UtcNow;
                wp.RowVersion++;
            }
        }
        if (wp.CurrentRunId is Guid runId)
        {
            var run = await db.AutomationRuns.SingleOrDefaultAsync(r => r.Id == runId, ct);
            if (run is not null && run.EndedAtUtc is null)
            {
                run.CancelRequestedAtUtc = DateTime.UtcNow;
                run.EndedAtUtc = DateTime.UtcNow;
                run.Status = nameof(WorkPackageStatus.Cancelled);
                run.RowVersion++;
            }
        }
        await AppendEventAsync(db, wp.Id, wp.CurrentRunId ?? Guid.Empty, "task.cancelled", reason, null, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await StatusAsync(workPackageId, ct);
    }

    public async Task<CommandResult<TaskStatusDto>> StatusAsync(Guid workPackageId, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var wp = await db.WorkPackages.AsNoTracking().SingleOrDefaultAsync(p => p.Id == workPackageId, ct);
        if (wp is null) return CommandResult<TaskStatusDto>.Rejected(AutomationErrorCodes.NotFound, "找不到任务。");
        var steps = wp.CurrentRunId is Guid runId
            ? await db.StepExecutions.AsNoTracking().Where(s => s.RunId == runId).OrderBy(s => s.StartedAtUtc).ToListAsync(ct)
            : [];
        var stepDtos = steps.Select(s => new StepStatusDto(s.Id, s.StepKey, Enum.Parse<StepStatus>(s.Status), s.AttemptNo,
            s.InputHash, s.OutputHash, s.ErrorCode, s.StartedAtUtc, s.CompletedAtUtc, s.FenceToken)).ToList();
        return CommandResult<TaskStatusDto>.Ok(new TaskStatusDto(
            await SummaryAsync(db, workPackageId, ct),
            stepDtos,
            [],
            ModelUsageDto.Empty,
            DateTime.UtcNow - wp.CreatedAtUtc));
    }

    public async Task<CommandResult<PagedTaskEvents>> EventsAsync(Guid workPackageId, long afterSequence, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var events = await db.TaskEvents.AsNoTracking()
            .Where(e => e.WorkPackageId == workPackageId && e.Sequence > afterSequence)
            .OrderBy(e => e.Sequence)
            .Take(500)
            .Select(e => new TaskEvent(e.Sequence, e.WorkPackageId, e.RunId, e.Type, e.Message, e.AtUtc, e.PayloadJson))
            .ToListAsync(ct);
        var next = events.Count == 0 ? afterSequence : events[^1].Sequence;
        return CommandResult<PagedTaskEvents>.Ok(new PagedTaskEvents(events, next));
    }

    public async Task AppendEventAsync(Guid workPackageId, Guid runId, string type, string message,
        string? payloadJson, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        await AppendEventAsync(db, workPackageId, runId, type, message, payloadJson, ct);
        await db.SaveChangesAsync(ct);
    }

    private static async Task AppendEventAsync(ManualStudioDbContext db, Guid workPackageId, Guid runId, string type,
        string message, string? payloadJson, CancellationToken ct)
    {
        var seq = await db.TaskEvents.Where(e => e.WorkPackageId == workPackageId).MaxAsync(e => (long?)e.Sequence, ct) ?? 0;
        db.TaskEvents.Add(new TaskEventRow
        {
            WorkPackageId = workPackageId, RunId = runId, Sequence = seq + 1, Type = type, Message = message,
            PayloadJson = payloadJson,
        });
    }

    private static async Task<WorkPackageSummary> SummaryAsync(ManualStudioDbContext db, Guid id, CancellationToken ct)
    {
        var wp = await db.WorkPackages.AsNoTracking().SingleAsync(p => p.Id == id, ct);
        return new WorkPackageSummary(wp.Id, wp.Name, Enum.Parse<WorkPackageStatus>(wp.Status),
            Enum.Parse<AutomationStage>(wp.CurrentStage), wp.RunGeneration, wp.CurrentRunId, wp.TargetMachineId,
            wp.CurrentDraftRevisionId?.ToString("D"), wp.SourceSetHash, 0, 0, wp.LastErrorCode,
            wp.CreatedAtUtc, wp.UpdatedAtUtc, wp.RowVersion);
    }


    public async Task<IReadOnlyList<WorkPackageSummary>> ListAsync(CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var rows = await db.WorkPackages.AsNoTracking().OrderByDescending(p => p.UpdatedAtUtc).ToListAsync(ct);
        var result = new List<WorkPackageSummary>();
        foreach (var wp in rows)
        {
            var draft = await (from d in db.AutomationDrafts.AsNoTracking()
                               join r in db.DraftRevisions.AsNoTracking() on d.CurrentRevisionId equals r.Id
                               where d.WorkPackageId == wp.Id select r.Id).FirstOrDefaultAsync(ct);
            var issues = draft == Guid.Empty ? "[]" : await db.DraftRevisions.AsNoTracking()
                .Where(r => r.Id == draft).Select(r => r.IssuesJson).SingleAsync(ct);
            var issueCount = 0;
            try { issueCount = System.Text.Json.JsonDocument.Parse(issues).RootElement.GetArrayLength(); } catch (System.Text.Json.JsonException) { }
            result.Add(new WorkPackageSummary(wp.Id, wp.Name, Enum.Parse<WorkPackageStatus>(wp.Status),
                Enum.Parse<AutomationStage>(wp.CurrentStage), wp.RunGeneration, wp.CurrentRunId, wp.TargetMachineId,
                draft == Guid.Empty ? null : draft.ToString("D"), wp.SourceSetHash,
                issueCount, issueCount, wp.LastErrorCode, wp.CreatedAtUtc, wp.UpdatedAtUtc, wp.RowVersion));
        }
        return result;
    }

    public async Task<IReadOnlyList<SourceRevisionSummary>> ListSourcesAsync(Guid workPackageId, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var rows = await (from art in db.SourceArtifacts.AsNoTracking()
                          join rev in db.SourceRevisions.AsNoTracking() on art.CurrentRevisionId equals rev.Id
                          where art.WorkPackageId == workPackageId && art.ArchivedAtUtc == null
                          orderby art.DisplayName
                          select new { art, rev }).ToListAsync(ct);
        return rows.Select(x => new SourceRevisionSummary(x.art.Id, x.rev.Id, x.rev.RevisionNo, x.art.DisplayName,
            Enum.TryParse<SourceRole>(x.rev.SourceRole, out var role) ? role : SourceRole.Other,
            x.rev.BlobHash, x.rev.ByteLength, x.rev.MediaType, x.rev.ParserVersion, x.rev.PrivacyClass,
            false, x.rev.CreatedAtUtc)).ToList();
    }

    public static string EmptySourceSetHash() => CanonicalJson.Hash(new { revisions = Array.Empty<object>() });

    public static string SourceSetHash(IEnumerable<(Guid ArtifactId, Guid RevisionId, int RevisionNo, string Role, string BlobHash)> sources) =>
        CanonicalJson.Hash(sources.OrderBy(s => s.RevisionId).Select(s => new
        {
            s.ArtifactId, s.RevisionId, s.RevisionNo, s.Role, s.BlobHash, Policy = AutomationLimits.PolicyVersion,
        }).ToList());
}
