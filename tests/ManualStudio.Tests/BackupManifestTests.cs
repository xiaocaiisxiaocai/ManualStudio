using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Automation;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace ManualStudio.Tests;

public sealed class BackupManifestTests : IDisposable
{
    private readonly List<string> _folders = [];

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var folder in _folders) Directory.Delete(folder, recursive: true);
    }

    private Site NewSite(bool migrate = true)
    {
        var root = Directory.CreateTempSubdirectory("ms-backupv2-").FullName;
        _folders.Add(root);
        var paths = new AppPaths(root);
        var factory = new DataContextFactory(paths);
        if (migrate) using (var db = factory.Create()) db.Database.Migrate();
        return new Site(paths, factory, new BackupService(paths, factory, "1.0.0+test"));
    }

    private sealed record Site(AppPaths Paths, DataContextFactory Factory, BackupService Backups);

    [Fact]
    public async Task Manifest_backup_restores_sources_and_workflow_rows_then_pauses_tasks()
    {
        var source = NewSite();
        await using (var db = source.Factory.Create())
        {
            db.Machines.Add(new Machine { Code = "BK-01", Name = "备份机" });
            await db.SaveChangesAsync();
        }
        var taskStore = new TaskStore(source.Factory);
        var sources = new SourceStore(source.Factory, source.Paths);
        var output = await taskStore.EnsureOutputRootAsync("输出", Path.Combine(source.Paths.Root, "out"));
        int machineId;
        await using (var db = source.Factory.Create()) machineId = await db.Machines.Select(m => m.Id).SingleAsync();
        var created = await taskStore.CreateTaskAsync(new CreateTaskCommand("备份任务", machineId, "{}", ["zh-TW"], null,
            output.Id, "{}"), ActorContext.System("test"));
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes("主電源 AC380V")))
        {
            var stored = await sources.StoreAsync(created.Value!.Id, "spec.txt", SourceRole.Spec, "text/plain",
                stream, SourcePrivacyClass.Normal, "{}", ActorContext.System("test"));
            Assert.True(stored.IsSuccess, stored.Message);
        }
        await using (var db = source.Factory.Create())
        {
            var wp = await db.WorkPackages.SingleAsync();
            wp.Status = nameof(WorkPackageStatus.Running);
            await db.SaveChangesAsync();
        }

        var zip = Path.Combine(source.Paths.Root, "v2.zip");
        var info = source.Backups.Create(zip);
        Assert.Equal(2, info.Format);
        Assert.True(info.WorkflowFiles > 0);
        using (var archive = ZipFile.OpenRead(zip))
        {
            Assert.Contains(archive.Entries, e => e.FullName == "manifest.json");
            Assert.Contains(archive.Entries, e => e.FullName.StartsWith("workflow/sources/", StringComparison.Ordinal));
        }

        var target = NewSite(migrate: false);
        target.Backups.Restore(zip);
        await using (var db = target.Factory.Create())
        {
            Assert.Equal("BK-01", (await db.Machines.SingleAsync()).Code);
            var wp = await db.WorkPackages.SingleAsync();
            Assert.Equal(nameof(WorkPackageStatus.Paused), wp.Status);
            
        }
        var workflowFiles = Directory.GetFiles(target.Paths.WorkflowDir, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(workflowFiles);
        Assert.Contains(workflowFiles, f => f.EndsWith(".txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Database_only_backup_keeps_active_workflow_files_and_refuses_missing_ones()
    {
        var site = NewSite();
        await using (var db = site.Factory.Create())
        {
            db.Machines.Add(new Machine { Code = "BK-02", Name = "备份机2" });
            await db.SaveChangesAsync();
        }
        var taskStore = new TaskStore(site.Factory);
        var sources = new SourceStore(site.Factory, site.Paths);
        var output = await taskStore.EnsureOutputRootAsync("输出", Path.Combine(site.Paths.Root, "out"));
        int machineId;
        await using (var db = site.Factory.Create()) machineId = await db.Machines.Select(m => m.Id).SingleAsync();
        var created = await taskStore.CreateTaskAsync(new CreateTaskCommand("备份任务2", machineId, "{}", ["zh-TW"],
            null, output.Id, "{}"), ActorContext.System("test"));
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes("主電源 AC380V")))
        {
            var stored = await sources.StoreAsync(created.Value!.Id, "spec.txt", SourceRole.Spec, "text/plain",
                stream, SourcePrivacyClass.Normal, "{}", ActorContext.System("test"));
            Assert.True(stored.IsSuccess, stored.Message);
        }

        // The daily automatic backup carries the database only; it must not wipe the active workflow directory.
        var databaseOnly = site.Backups.AutoBackup(DateTime.Now);
        Assert.NotNull(databaseOnly);
        Assert.Equal(0, site.Backups.Inspect(databaseOnly!).WorkflowFiles);
        var before = Directory.GetFiles(site.Paths.WorkflowDir, "*", SearchOption.AllDirectories).Length;
        Assert.True(before > 0);

        site.Backups.Restore(databaseOnly!);
        Assert.Equal(before, Directory.GetFiles(site.Paths.WorkflowDir, "*", SearchOption.AllDirectories).Length);
        await using (var db = site.Factory.Create())
            Assert.Equal("BK-02", (await db.Machines.SingleAsync()).Code);

        // Existing paths are not enough: the bytes must still hash to the recorded value.
        var sourceFile = Directory.GetFiles(Path.Combine(site.Paths.WorkflowDir, "sources"), "*",
            SearchOption.AllDirectories).First();
        await File.AppendAllTextAsync(sourceFile, "tampered");
        Assert.Throws<InvalidDataException>(() => site.Backups.Restore(databaseOnly!));

        // When the referenced bytes are gone, restoring must be refused before anything is replaced.
        foreach (var file in Directory.GetFiles(Path.Combine(site.Paths.WorkflowDir, "sources"), "*",
                     SearchOption.AllDirectories))
            File.Delete(file);
        Assert.Throws<InvalidDataException>(() => site.Backups.Restore(databaseOnly!));
        await using (var db = site.Factory.Create())
            Assert.Equal("BK-02", (await db.Machines.SingleAsync()).Code);
    }

    [Fact]
    public void Manifest_hash_mismatch_or_unknown_schema_is_rejected_without_touching_local_data()
    {
        var source = NewSite();
        var zip = Path.Combine(source.Paths.Root, "v2.zip");
        source.Backups.Create(zip);
        var corrupt = Path.Combine(source.Paths.Root, "corrupt.zip");
        File.Copy(zip, corrupt, true);
        using (var archive = ZipFile.Open(corrupt, ZipArchiveMode.Update))
        {
            var entry = archive.Entries.First(e => e.FullName == "manualstudio.db");
            using var stream = entry.Open();
            stream.Seek(0, SeekOrigin.Begin);
            stream.WriteByte(0xFF);
        }
        var target = NewSite();
        using (var db = target.Factory.Create())
        {
            db.Machines.Add(new Machine { Code = "LOCAL", Name = "本地" });
            db.SaveChanges();
        }
        var error = Assert.Throws<InvalidDataException>(() => target.Backups.Restore(corrupt));
        Assert.Contains("哈希", error.Message);
        using (var db = target.Factory.Create())
            Assert.Equal("LOCAL", db.Machines.Single().Code);

        var unknown = Path.Combine(source.Paths.Root, "unknown.zip");
        File.Copy(zip, unknown, true);
        using (var archive = ZipFile.Open(unknown, ZipArchiveMode.Update))
        {
            var entry = archive.GetEntry("manifest.json")!;
            string json;
            using (var reader = new StreamReader(entry.Open())) json = reader.ReadToEnd();
            entry.Delete();
            var replacement = archive.CreateEntry("manifest.json");
            using var writer = new StreamWriter(replacement.Open());
            writer.Write(json.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99"));
        }
        Assert.Throws<InvalidDataException>(() => target.Backups.Restore(unknown));
        using (var db = target.Factory.Create())
            Assert.Equal("LOCAL", db.Machines.Single().Code);
    }

    [Fact]
    public void V1_backup_restores_database_and_assets_but_leaves_workflow_explicitly_empty()
    {
        var source = NewSite();
        Directory.CreateDirectory(source.Paths.AssetsDir);
        File.WriteAllText(Path.Combine(source.Paths.AssetsDir, "picture.txt"), "asset");
        var full = Path.Combine(source.Paths.Root, "full.zip");
        source.Backups.Create(full);
        var v1 = Path.Combine(source.Paths.Root, "v1.zip");
        using (var input = ZipFile.OpenRead(full))
        using (var output = ZipFile.Open(v1, ZipArchiveMode.Create))
        {
            foreach (var entry in input.Entries.Where(e => e.FullName == "manualstudio.db"
                         || e.FullName == "backup.json" || e.FullName.StartsWith("assets/", StringComparison.Ordinal)))
            {
                var newEntry = output.CreateEntry(entry.FullName);
                using var from = entry.Open();
                using var to = newEntry.Open();
                from.CopyTo(to);
            }
        }
        using (var archive = ZipFile.Open(v1, ZipArchiveMode.Update))
        {
            var entry = archive.GetEntry("backup.json")!;
            string json;
            using (var reader = new StreamReader(entry.Open())) json = reader.ReadToEnd();
            entry.Delete();
            var node = JsonNode.Parse(json)!.AsObject();
            node["format"] = 1;
            node["workflowFiles"] = 0;
            using var writer = new StreamWriter(archive.CreateEntry("backup.json").Open(), new UTF8Encoding(false));
            writer.Write(node.ToJsonString());
        }

        var target = NewSite();
        Directory.CreateDirectory(target.Paths.WorkflowDir);
        File.WriteAllText(Path.Combine(target.Paths.WorkflowDir, "local-workflow.txt"), "local");
        target.Backups.Restore(v1);
        Assert.Empty(Directory.GetFiles(target.Paths.WorkflowDir, "*", SearchOption.AllDirectories));
        Assert.Contains("local", File.ReadAllText(Path.Combine(Directory.GetDirectories(target.Paths.Root, "manualstudio.before-restore-workflow-*").Single(), "local-workflow.txt")));
        Assert.Equal("asset", File.ReadAllText(Path.Combine(target.Paths.AssetsDir, "picture.txt")));
    }
}
