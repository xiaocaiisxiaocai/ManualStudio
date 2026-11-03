using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Automation;

/// <summary>
/// Lease, fence and step-commit implementation. A lease takeover increments FenceToken; a normal retry
/// never touches RunGeneration. Late workers are rejected by checking both values before a write.
/// </summary>
public sealed class RunRepository(DataContextFactory factory) : IRunRepository
{
    public async Task<CommandResult<RunLease>> TryAcquireLeaseAsync(Guid runId, string workerId, long expectedVersion,
        TimeSpan leaseDuration, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workerId))
            return CommandResult<RunLease>.Rejected(AutomationErrorCodes.Forbidden, "worker 标识不能为空。");
        if (leaseDuration <= TimeSpan.Zero)
            return CommandResult<RunLease>.Rejected(AutomationErrorCodes.SourceInvalid, "租约时长必须大于零。");

        var now = DateTime.UtcNow;
        var expires = now + leaseDuration;
        await using var db = factory.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var affected = await db.AutomationRuns
            .Where(r => r.Id == runId
                        && r.RowVersion == expectedVersion
                        && r.CancelRequestedAtUtc == null
                        && (r.LeaseOwner == null || r.LeaseExpiresAtUtc == null || r.LeaseExpiresAtUtc < now || r.LeaseOwner == workerId))
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.LeaseOwner, workerId)
                .SetProperty(r => r.LeaseExpiresAtUtc, expires)
                .SetProperty(r => r.FenceToken, r => r.FenceToken + 1)
                .SetProperty(r => r.RowVersion, r => r.RowVersion + 1), ct);
        if (affected == 0)
        {
            await tx.RollbackAsync(ct);
            var current = await db.AutomationRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, ct);
            return current is null
                ? CommandResult<RunLease>.Rejected(AutomationErrorCodes.NotFound, "找不到运行记录。")
                : CommandResult<RunLease>.Conflict(AutomationErrorCodes.RunLeaseLost, "运行已被其他 worker 持有或版本已变化。", current.RowVersion);
        }

        var row = await db.AutomationRuns.AsNoTracking().SingleAsync(r => r.Id == runId, ct);
        await tx.CommitAsync(ct);
        return CommandResult<RunLease>.Ok(new RunLease(runId, workerId, row.FenceToken, expires, row.RowVersion));
    }

    public async Task<CommandResult<RunLease>> RenewLeaseAsync(RunScope scope, TimeSpan leaseDuration, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var expires = now + leaseDuration;
        await using var db = factory.Create();
        var affected = await db.AutomationRuns
            .Where(r => r.Id == scope.RunId
                        && r.FenceToken == scope.FenceToken
                        && r.CancelRequestedAtUtc == null
                        // An expired lease cannot be extended by its old holder: a takeover must bump the fence first.
                        && r.LeaseExpiresAtUtc != null && r.LeaseExpiresAtUtc > now)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.LeaseExpiresAtUtc, expires)
                .SetProperty(r => r.RowVersion, r => r.RowVersion + 1), ct);
        if (affected == 0)
            return CommandResult<RunLease>.Conflict(AutomationErrorCodes.RunLeaseLost, "租约已失效或已过期，需重新领取。");
        var row = await db.AutomationRuns.AsNoTracking().SingleAsync(r => r.Id == scope.RunId, ct);
        return CommandResult<RunLease>.Ok(new RunLease(scope.RunId, row.LeaseOwner ?? "", row.FenceToken, expires, row.RowVersion));
    }

    public async Task<CommandResult> ReleaseLeaseAsync(RunScope scope, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var affected = await db.AutomationRuns
            .Where(r => r.Id == scope.RunId && r.FenceToken == scope.FenceToken)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.LeaseOwner, (string?)null)
                .SetProperty(r => r.LeaseExpiresAtUtc, (DateTime?)null)
                .SetProperty(r => r.RowVersion, r => r.RowVersion + 1), ct);
        return affected == 1
            ? CommandResult.Ok()
            : CommandResult.Conflict(AutomationErrorCodes.RunLeaseLost, "租约已失效或已被接管。");
    }

    public async Task<CommandResult> TryCommitStepAsync(RunScope scope, string stepKey, RunStepOutput output,
        string expectedInputHash, CancellationToken ct = default)
    {
        if (output.InputHash != expectedInputHash)
            return CommandResult.Rejected(AutomationErrorCodes.DraftStale, "步骤输入已变化，拒绝写入旧结果。");

        await using var db = factory.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var run = await db.AutomationRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == scope.RunId, ct);
        if (run is null)
            return CommandResult.Rejected(AutomationErrorCodes.NotFound, "找不到运行记录。");
        if (run.Generation != scope.RunGeneration || run.FenceToken != scope.FenceToken)
            return CommandResult.Conflict(AutomationErrorCodes.RunLeaseLost, "运行代次或 lease 已变化，拒绝迟到结果。");
        if (run.CancelRequestedAtUtc is not null)
            return CommandResult.Cancelled("运行已请求取消，不写入新结果。");
        if (run.LeaseExpiresAtUtc is null || run.LeaseExpiresAtUtc.Value <= DateTime.UtcNow)
            return CommandResult.Conflict(AutomationErrorCodes.RunLeaseLost, "租约已过期，拒绝写入结果；请重新领取租约。");

        var existing = await db.StepExecutions
            .Where(s => s.RunId == scope.RunId && s.StepKey == stepKey && s.InputHash == expectedInputHash)
            .OrderByDescending(s => s.AttemptNo)
            .FirstOrDefaultAsync(ct);
        if (existing is { Status: nameof(StepStatus.Succeeded) })
            return CommandResult.Already();

        var attempt = existing is null ? 1 : await db.StepExecutions
            .Where(s => s.RunId == scope.RunId && s.StepKey == stepKey)
            .MaxAsync(s => s.AttemptNo, ct) + 1;

        db.StepExecutions.Add(new StepExecutionRow
        {
            RunId = scope.RunId,
            StepKey = stepKey,
            InputHash = expectedInputHash,
            AttemptNo = attempt,
            Status = output.Status.ToString(),
            FenceToken = scope.FenceToken,
            OutputJson = output.OutputJson,
            OutputHash = output.OutputHash,
            OutputBlobHash = output.BlobHash,
            ErrorCode = output.ErrorCode,
            ErrorMessage = output.ErrorMessage,
            StartedAtUtc = DateTime.UtcNow,
            CompletedAtUtc = output.Status is StepStatus.Succeeded or StepStatus.Failed or StepStatus.Cancelled
                ? DateTime.UtcNow
                : null,
        });
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return CommandResult.Ok();
        }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(ct);
            var winner = await db.StepExecutions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.RunId == scope.RunId && s.StepKey == stepKey
                    && s.InputHash == expectedInputHash && s.Status == nameof(StepStatus.Succeeded), ct);
            return winner is not null
                ? CommandResult.Already()
                : CommandResult.Conflict(AutomationErrorCodes.RunLeaseLost, "步骤已被并发写入，请重新读取。");
        }
    }

    public async Task<CommandResult> TryCommitCheckpointHeadAsync(RunScope scope, CheckpointRef checkpoint,
        string expectedPreviousHash, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var run = await db.AutomationRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == scope.RunId, ct);
        if (run is null) return CommandResult.Rejected(AutomationErrorCodes.NotFound, "找不到运行记录。");
        if (run.Generation != scope.RunGeneration || run.FenceToken != scope.FenceToken)
            return CommandResult.Conflict(AutomationErrorCodes.RunLeaseLost, "运行代次或 lease 已变化。");
        if ((run.CheckpointHeadHash ?? "") != (expectedPreviousHash ?? ""))
            return CommandResult.Conflict(AutomationErrorCodes.ReviewConflict, "checkpoint head 已变化，拒绝覆盖。");

        var duplicate = await db.WorkflowCheckpoints.AsNoTracking()
            .FirstOrDefaultAsync(c => c.RunId == scope.RunId && c.PayloadHash == checkpoint.PayloadHash, ct);
        if (duplicate is not null)
            return CommandResult.Already();

        var sequence = run.CheckpointHeadId is null
            ? 1
            : await db.WorkflowCheckpoints.Where(c => c.RunId == scope.RunId).MaxAsync(c => c.Sequence, ct) + 1;
        db.WorkflowCheckpoints.Add(new WorkflowCheckpointRow
        {
            RunId = scope.RunId,
            Sequence = sequence,
            WorkflowVersion = checkpoint.WorkflowVersion,
            FrameworkVersion = "microsoft.agents.ai/1.27.0",
            SchemaVersion = "1",
            PayloadHash = checkpoint.PayloadHash,
            PayloadBlobHash = checkpoint.PayloadHash,
        });
        var affected = await db.AutomationRuns
            .Where(r => r.Id == scope.RunId && r.FenceToken == scope.FenceToken)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.CheckpointHeadId, checkpoint.CheckpointId)
                .SetProperty(r => r.CheckpointHeadHash, checkpoint.PayloadHash)
                .SetProperty(r => r.RowVersion, r => r.RowVersion + 1), ct);
        if (affected == 0)
        {
            await tx.RollbackAsync(ct);
            return CommandResult.Conflict(AutomationErrorCodes.RunLeaseLost, "运行 head 已被其他 worker 更新。");
        }
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return CommandResult.Ok();
        }
        catch (DbUpdateException)
        {
            await tx.RollbackAsync(ct);
            return CommandResult.Conflict(AutomationErrorCodes.RunLeaseLost, "checkpoint 已被并发写入。");
        }
    }

    public async Task<CommandResult<IReadOnlyList<StepStatusDto>>> GetStepsAsync(Guid runId, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        if (!await db.AutomationRuns.AnyAsync(r => r.Id == runId, ct))
            return CommandResult<IReadOnlyList<StepStatusDto>>.Rejected(AutomationErrorCodes.NotFound, "找不到运行记录。");
        var rows = await db.StepExecutions.AsNoTracking()
            .Where(s => s.RunId == runId)
            .OrderBy(s => s.StartedAtUtc)
            .ToListAsync(ct);
        var steps = rows.Select(s => new StepStatusDto(s.Id, s.StepKey, Enum.Parse<StepStatus>(s.Status), s.AttemptNo,
            s.InputHash, s.OutputHash, s.ErrorCode, s.StartedAtUtc, s.CompletedAtUtc, s.FenceToken)).ToList();
        return CommandResult<IReadOnlyList<StepStatusDto>>.Ok(steps);
    }
}
