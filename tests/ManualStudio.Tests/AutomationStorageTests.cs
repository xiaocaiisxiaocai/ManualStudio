using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Automation;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace ManualStudio.Tests;

public sealed class AutomationStorageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-automation-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly TaskStore _tasks;
    private readonly RunRepository _runs;

    public AutomationStorageTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _tasks = new TaskStore(_factory);
        _runs = new RunRepository(_factory);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Migration_adds_workflow_tables_without_losing_existing_rows()
    {
        var oldRoot = Directory.CreateTempSubdirectory("ms-upgrade-").FullName;
        try
        {
            var oldFactory = new DataContextFactory(new AppPaths(oldRoot));
            await using (var db = oldFactory.Create())
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync("20261101064040_MachineDocuments");
                db.Machines.Add(new Machine { Code = "LEGACY-01", Name = "既有機型" });
                db.Modules.Add(TestData.Text("legacy.intro", "既有模組"));
                await db.SaveChangesAsync();
            }

            await using (var db = oldFactory.Create())
            {
                await db.Database.MigrateAsync();
                Assert.Equal("既有機型", (await db.Machines.SingleAsync(m => m.Code == "LEGACY-01")).Name);
                Assert.True(await db.Modules.AnyAsync(m => m.Key == "legacy.intro"));
                var applied = await db.Database.GetAppliedMigrationsAsync();
                Assert.Contains(applied, m => m.EndsWith("_AutomationWorkflow", StringComparison.Ordinal));
                Assert.True(await TableExists(db, "WorkPackages"));
                Assert.True(await TableExists(db, "PublicationArtifacts"));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(oldRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Expired_lease_takeover_bumps_fence_and_rejects_old_worker()
    {
        var (package, run) = await NewRunningTask();
        long Version() => ReadRun(run.RunId).RowVersion;

        var first = await _runs.TryAcquireLeaseAsync(run.RunId, "worker-1", Version(), TimeSpan.FromMinutes(1));
        Assert.True(first.IsSuccess, first.Message);
        Assert.Equal(1, first.Value!.FenceToken);

        var blocked = await _runs.TryAcquireLeaseAsync(run.RunId, "worker-2", Version(), TimeSpan.FromMinutes(1));
        Assert.Equal(CommandStatus.Conflict, blocked.Status);

        await using (var db = _factory.Create())
            await db.AutomationRuns.Where(r => r.Id == run.RunId).ExecuteUpdateAsync(s =>
                s.SetProperty(r => r.LeaseExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)));

        var takeover = await _runs.TryAcquireLeaseAsync(run.RunId, "worker-2", Version(), TimeSpan.FromMinutes(1));
        Assert.True(takeover.IsSuccess, takeover.Message);
        Assert.Equal(2, takeover.Value!.FenceToken);

        var oldScope = Scope(package.Id, run.RunId, 1, 1);
        var late = await _runs.TryCommitStepAsync(oldScope, "Ingest", SuccessOutput("hash-a"), "hash-a");
        Assert.Equal(CommandStatus.Conflict, late.Status);
        Assert.Equal(AutomationErrorCodes.RunLeaseLost, late.ErrorCode);

        var currentScope = Scope(package.Id, run.RunId, 1, 2);
        var ok = await _runs.TryCommitStepAsync(currentScope, "Ingest", SuccessOutput("hash-a"), "hash-a");
        Assert.True(ok.IsSuccess, ok.Message);
    }

    [Fact]
    public async Task Step_retry_is_idempotent_and_does_not_change_generation()
    {
        var (package, run) = await NewRunningTask();
        var lease = await _runs.TryAcquireLeaseAsync(run.RunId, "worker", ReadRun(run.RunId).RowVersion, TimeSpan.FromMinutes(1));
        var scope = Scope(package.Id, run.RunId, 1, lease.Value!.FenceToken);

        Assert.True((await _runs.TryCommitStepAsync(scope, "Extract", SuccessOutput("input-1"), "input-1")).IsSuccess);
        Assert.Equal(CommandStatus.AlreadyApplied,
            (await _runs.TryCommitStepAsync(scope, "Extract", SuccessOutput("input-1"), "input-1")).Status);
        Assert.True((await _runs.TryCommitStepAsync(scope, "Extract", SuccessOutput("input-2"), "input-2")).IsSuccess);

        await using var db = _factory.Create();
        Assert.Equal(1, await db.AutomationRuns.Where(r => r.Id == run.RunId).Select(r => r.Generation).SingleAsync());
        Assert.Equal(2, await db.StepExecutions.CountAsync(s => s.RunId == run.RunId));
        Assert.Equal(1, await db.StepExecutions.CountAsync(s => s.RunId == run.RunId && s.InputHash == "input-1"));
    }

    [Fact]
    public async Task Database_rejects_updates_and_deletes_of_append_only_rows()
    {
        var (package, run) = await NewRunningTask();
        Guid revisionId;
        Guid draftRevisionId;
        await using (var db = _factory.Create())
        {
            var artifact = new SourceArtifactRow { WorkPackageId = package.Id, DisplayName = "manual.doc", Kind = "ReferenceManual" };
            db.SourceArtifacts.Add(artifact);
            db.SourceBlobs.Add(new SourceBlobRow { Hash = new string('a', 64), RelativePath = "sources/aa", Length = 3, MediaType = "application/msword" });
            var revision = new SourceRevisionRow
            {
                SourceArtifactId = artifact.Id, RevisionNo = 1, BlobHash = new string('a', 64), ByteLength = 3,
                MediaType = "application/msword", SourceRole = "ReferenceManual",
            };
            db.SourceRevisions.Add(revision);
            var draft = new AutomationDraftRow { WorkPackageId = package.Id };
            db.AutomationDrafts.Add(draft);
            var draftRevision = new DraftRevisionRow
            {
                DraftId = draft.Id, RevisionNo = 1, InputSnapshotHash = "i", SourceSetHash = "s",
                DraftTreeBlobHash = "t", ChangeSetHash = "c", ContentHash = "h", CreatedByRunId = run.RunId,
            };
            db.DraftRevisions.Add(draftRevision);
            await db.SaveChangesAsync();
            revisionId = revision.Id;
            draftRevisionId = draftRevision.Id;

            await Assert.ThrowsAsync<SqliteException>(() => db.SourceRevisions
                .Where(r => r.Id == revisionId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.BlobHash, "b")));
            await Assert.ThrowsAsync<SqliteException>(() => db.SourceRevisions
                .Where(r => r.Id == revisionId).ExecuteDeleteAsync());
            await Assert.ThrowsAsync<SqliteException>(() => db.DraftRevisions
                .Where(r => r.Id == draftRevisionId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.ContentHash, "other")));

            // FK Restrict: the blob is still referenced by the immutable revision.
            Assert.Throws<SqliteException>(() => db.Database.ExecuteSqlRaw(
                "DELETE FROM SourceBlobs WHERE Hash = $h", new SqliteParameter("$h", new string('a', 64))));
            await Assert.ThrowsAsync<SqliteException>(() => db.SourceBlobs
                .Where(b => b.Hash == new string('a', 64))
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.RelativePath, "elsewhere")));
        }
    }

    [Fact]
    public async Task Duplicate_revision_numbers_and_stale_start_are_rejected()
    {
        var (package, run) = await NewRunningTask();
        await using (var db = _factory.Create())
        {
            var draft = new AutomationDraftRow { WorkPackageId = package.Id };
            db.AutomationDrafts.Add(draft);
            db.DraftRevisions.Add(new DraftRevisionRow
            {
                DraftId = draft.Id, RevisionNo = 1, InputSnapshotHash = "i", SourceSetHash = "s",
                DraftTreeBlobHash = "t", ChangeSetHash = "c", ContentHash = "h", CreatedByRunId = run.RunId,
            });
            db.DraftRevisions.Add(new DraftRevisionRow
            {
                DraftId = draft.Id, RevisionNo = 1, InputSnapshotHash = "i2", SourceSetHash = "s2",
                DraftTreeBlobHash = "t2", ChangeSetHash = "c2", ContentHash = "h2", CreatedByRunId = run.RunId,
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        var stale = await _tasks.StartFirstRunAsync(package.Id, 0, ActorContext.System("test"));
        Assert.Equal(CommandStatus.Conflict, stale.Status);
    }

    [Fact]
    public async Task Task_events_have_ordered_sequences_and_are_queryable()
    {
        var (package, _) = await NewRunningTask();
        await _tasks.AppendEventAsync(package.Id, Guid.Empty, "test", "第一件事", null);
        await _tasks.AppendEventAsync(package.Id, Guid.Empty, "test", "第二件事", null);
        var page = await _tasks.EventsAsync(package.Id, 0);
        Assert.True(page.IsSuccess);
        Assert.Equal(new[] { "任务「测试任务」已建立", "第 1 次生成已开始", "第一件事", "第二件事" },
            page.Value!.Events.Select(e => e.Message).ToArray());
        Assert.Equal(4, page.Value.NextSequence);
    }

    private async Task<(WorkPackageSummary Package, RunHandle Run)> NewRunningTask()
    {
        OutputRoot root;
        await using (var db = _factory.Create())
        {
            db.Machines.Add(new Machine { Code = "T-01", Name = "測試機" });
            await db.SaveChangesAsync();
            root = await _tasks.EnsureOutputRootAsync("测试输出", Path.Combine(_root, "exports"));
        }
        var machineId = await MachineId("T-01");
        var created = await _tasks.CreateTaskAsync(new CreateTaskCommand("测试任务", machineId, null, ["zh-TW"], null,
            root.Id, "{}"), ActorContext.System("test"));
        Assert.True(created.IsSuccess, created.Message);
        var started = await _tasks.StartFirstRunAsync(created.Value!.Id, created.Value.RowVersion, ActorContext.System("test"));
        Assert.True(started.IsSuccess, started.Message);
        return (created.Value, started.Value!);
    }

    private async Task<int> MachineId(string code)
    {
        await using var db = _factory.Create();
        return await db.Machines.Where(m => m.Code == code).Select(m => m.Id).SingleAsync();
    }

    private AutomationRunRow ReadRun(Guid id)
    {
        using var db = _factory.Create();
        return db.AutomationRuns.AsNoTracking().Single(r => r.Id == id);
    }

    private static RunScope Scope(Guid package, Guid run, long generation, long fence) =>
        new(package, run, generation, fence, null, ActorContext.System("test"), "source-set");

    private static RunStepOutput SuccessOutput(string inputHash) =>
        new(inputHash, "{}", "out", null, StepStatus.Succeeded, null, null, false);

    private static async Task<bool> TableExists(ManualStudioDbContext db, string table)
    {
        var connection = db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "$name";
        parameter.Value = table;
        command.Parameters.Add(parameter);
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync();
        return Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
    }
}
