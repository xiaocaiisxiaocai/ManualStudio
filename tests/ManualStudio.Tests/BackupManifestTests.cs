using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using ManualStudio.Core.Model;
using ManualStudio.Data;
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
    public async Task Manifest_backup_restores_database_and_pictures()
    {
        var source = NewSite();
        await using (var db = source.Factory.Create())
        {
            db.Machines.Add(new Machine { Code = "BK-01", Name = "备份机" });
            await db.SaveChangesAsync();
        }
        Directory.CreateDirectory(source.Paths.AssetsDir);
        File.WriteAllText(Path.Combine(source.Paths.AssetsDir, "picture.txt"), "asset");

        var zip = Path.Combine(source.Paths.Root, "v2.zip");
        var info = source.Backups.Create(zip);
        Assert.Equal(2, info.Format);
        Assert.Equal(0, info.WorkflowFiles);
        using (var archive = ZipFile.OpenRead(zip))
        {
            Assert.Contains(archive.Entries, e => e.FullName == "manifest.json");
            Assert.DoesNotContain(archive.Entries, e => e.FullName.StartsWith("workflow/", StringComparison.Ordinal));
        }

        var target = NewSite(migrate: false);
        target.Backups.Restore(zip);
        await using (var db = target.Factory.Create())
            Assert.Equal("BK-01", (await db.Machines.SingleAsync()).Code);
        Assert.Equal("asset", File.ReadAllText(Path.Combine(target.Paths.AssetsDir, "picture.txt")));
    }

    /// <summary>
    /// Backups made while the automation workflow existed carry <c>workflow/</c> files. They are still verified (a
    /// corrupted archive is refused), but the restore no longer installs them anywhere.
    /// </summary>
    [Fact]
    public async Task Workflow_files_of_older_backups_are_verified_but_not_installed()
    {
        var source = NewSite();
        await using (var db = source.Factory.Create())
        {
            db.Machines.Add(new Machine { Code = "BK-02", Name = "备份机2" });
            await db.SaveChangesAsync();
        }
        var zip = Path.Combine(source.Paths.Root, "old.zip");
        source.Backups.Create(zip);
        var payload = Encoding.UTF8.GetBytes("主電源 AC380V");
        AddWorkflowEntry(zip, "workflow/sources/ab/abcdef.txt", payload, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload)));

        var target = NewSite(migrate: false);
        target.Backups.Restore(zip);
        await using (var db = target.Factory.Create())
            Assert.Equal("BK-02", (await db.Machines.SingleAsync()).Code);
        Assert.False(Directory.Exists(Path.Combine(target.Paths.Root, "workflow")));

        var corrupt = Path.Combine(source.Paths.Root, "corrupt-workflow.zip");
        source.Backups.Create(corrupt);
        AddWorkflowEntry(corrupt, "workflow/sources/ab/abcdef.txt", payload, new string('0', 64));
        var error = Assert.Throws<InvalidDataException>(() => NewSite(migrate: false).Backups.Restore(corrupt));
        Assert.Contains("哈希", error.Message);
    }

    private static void AddWorkflowEntry(string zip, string entryName, byte[] payload, string sha256)
    {
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Update);
        using (var stream = archive.CreateEntry(entryName).Open())
            stream.Write(payload);
        var manifestEntry = archive.GetEntry("manifest.json")!;
        string json;
        using (var reader = new StreamReader(manifestEntry.Open())) json = reader.ReadToEnd();
        manifestEntry.Delete();
        var manifest = JsonNode.Parse(json)!.AsObject();
        var files = manifest["files"]!.AsArray();
        files.Add(new JsonObject
        {
            ["path"] = entryName, ["length"] = payload.Length, ["sha256"] = sha256, ["category"] = "workflow",
        });
        using var writer = new StreamWriter(archive.CreateEntry("manifest.json").Open(), new UTF8Encoding(false));
        writer.Write(manifest.ToJsonString());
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
    public void V1_backup_restores_database_and_assets()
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
        target.Backups.Restore(v1);
        Assert.Equal("asset", File.ReadAllText(Path.Combine(target.Paths.AssetsDir, "picture.txt")));
    }
}
