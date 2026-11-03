using System.IO.Compression;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public sealed class BackupTests : IDisposable
{
    private readonly List<string> _folders = [];

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var folder in _folders)
            Directory.Delete(folder, recursive: true);
    }

    private (AppPaths Paths, DataContextFactory Factory, BackupService Backups, MachineService Machines) NewSite()
    {
        var root = Directory.CreateTempSubdirectory("ms-backup-").FullName;
        _folders.Add(root);
        var paths = new AppPaths(root);
        var factory = new DataContextFactory(paths);
        DataBootstrap.Initialize(paths, factory, new AssetStore(paths), SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory));
        return (paths, factory, new BackupService(paths, factory, "1.0.0+test"), new MachineService(factory));
    }

    [Fact]
    public void A_full_backup_restores_everything_into_another_data_folder()
    {
        var source = NewSite();
        source.Machines.Derive(source.Machines.List().Single().Id, "CSZR-104C", "新機型");
        var zipPath = Path.Combine(source.Paths.Root, "backup.zip");

        var info = source.Backups.Create(zipPath);

        Assert.Equal((2, true), (info.Machines, info.HasPictures));
        Assert.True(info.Pictures > 10);
        using (var db = source.Factory.Create()) Assert.Equal(db.Database.GetMigrations().Last(), info.LastMigration);
        using (var zip = ZipFile.OpenRead(zipPath))
            Assert.Contains(zip.Entries, e => e.FullName == "assets/cszr103c-auto.jpg");

        var target = NewSite();
        File.Delete(Path.Combine(target.Paths.AssetsDir, "cszr103c-auto.jpg"));
        Assert.Single(target.Machines.List());

        target.Backups.Restore(zipPath);

        Assert.Equal(["CSZR-103C", "CSZR-104C"], target.Machines.List().Select(m => m.Code).Order());
        Assert.True(File.Exists(Path.Combine(target.Paths.AssetsDir, "cszr103c-auto.jpg")));
        var safety = Assert.Single(Directory.GetFiles(target.Paths.Root, "manualstudio.before-restore-*.db"));
        using var check = new SqliteConnection($"Data Source={safety};Pooling=False");
        check.Open();
        using var command = check.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Machines";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public void Backups_include_changes_still_in_the_write_ahead_log()
    {
        var site = NewSite();
        using var open = new SqliteConnection($"Data Source={site.Paths.DatabasePath}");
        open.Open();
        site.Machines.Derive(site.Machines.List().Single().Id, "CSZR-105C", "仍在 WAL");
        var zipPath = Path.Combine(site.Paths.Root, "b.zip");

        Assert.Equal(2, site.Backups.Create(zipPath).Machines);
    }

    [Fact]
    public void Restore_safety_database_includes_commits_from_the_old_write_ahead_log()
    {
        var source = NewSite();
        var zipPath = Path.Combine(source.Paths.Root, "restore.zip");
        source.Backups.Create(zipPath);
        var target = NewSite();
        using (var anchor = new SqliteConnection($"Data Source={target.Paths.DatabasePath}"))
        {
            anchor.Open();
            using var wal = anchor.CreateCommand();
            wal.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;";
            wal.ExecuteNonQuery();
            target.Machines.Derive(target.Machines.List().Single().Id, "LOCAL-WAL", "仅在旧库");
            Assert.True(File.Exists(target.Paths.DatabasePath + "-wal"));
        }

        target.Backups.Restore(zipPath);

        var safety = Assert.Single(Directory.GetFiles(target.Paths.Root, "manualstudio.before-restore-*.db"));
        using var check = new SqliteConnection($"Data Source={safety};Pooling=False");
        check.Open();
        using var command = check.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Machines WHERE Code = 'LOCAL-WAL'";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public void Backups_from_a_newer_version_are_refused_and_nothing_changes()
    {
        var source = NewSite();
        using (var db = source.Factory.Create())
        {
            db.Database.ExecuteSqlRaw("INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29991231000000_Future', '99.0')");
        }
        var zipPath = Path.Combine(source.Paths.Root, "future.zip");
        source.Backups.Create(zipPath);
        var target = NewSite();
        target.Machines.Derive(target.Machines.List().Single().Id, "LOCAL", "本機");

        var error = Assert.Throws<InvalidDataException>(() => target.Backups.Restore(zipPath));

        Assert.Contains("较新版本", error.Message);
        Assert.Equal(2, target.Machines.List().Count);
        Assert.Empty(Directory.GetFiles(target.Paths.Root, "manualstudio.before-restore-*.db"));
        Assert.Throws<InvalidDataException>(() => target.Backups.Inspect(Path.Combine(source.Paths.AssetsDir, "cszr103c-auto.jpg")) );
    }

    [Fact]
    public void Automatic_backups_run_once_a_day_and_keep_a_week()
    {
        var site = NewSite();
        Directory.CreateDirectory(site.Paths.BackupsDir);
        for (var day = 1; day <= 8; day++)
            File.WriteAllText(Path.Combine(site.Paths.BackupsDir, $"自动备份-202610{day:D2}.zip"), "");

        var first = site.Backups.AutoBackup(new DateTime(2026, 11, 1, 9, 0, 0));
        var second = site.Backups.AutoBackup(new DateTime(2026, 11, 1, 15, 0, 0));

        Assert.NotNull(first);
        Assert.Null(second);
        var kept = Directory.GetFiles(site.Paths.BackupsDir).Select(Path.GetFileName).Order().ToList();
        Assert.Equal(BackupService.AutoBackupsKept, kept.Count);
        Assert.Equal("自动备份-20261101.zip", kept[^1]);
        Assert.DoesNotContain("自动备份-20261002.zip", kept);
        var info = site.Backups.Inspect(first);
        Assert.False(info.HasPictures);
        Assert.Equal(1, info.Machines);
    }

    [Fact]
    public void Restore_replaces_conflicting_picture_content_and_keeps_the_previous_file()
    {
        var source = NewSite();
        source.Machines.Derive(source.Machines.List().Single().Id, "RESTORED", "恢复机型");
        var pictureName = "cszr103c-auto.jpg";
        var restoredPicture = new byte[] { 9, 8, 7, 6 };
        File.WriteAllBytes(Path.Combine(source.Paths.AssetsDir, pictureName), restoredPicture);
        var zipPath = Path.Combine(source.Paths.Root, "conflict.zip");
        source.Backups.Create(zipPath);
        var target = NewSite();
        var targetPicture = Path.Combine(target.Paths.AssetsDir, pictureName);
        var previousPicture = File.ReadAllBytes(targetPicture);

        target.Backups.Restore(zipPath);

        Assert.Equal(restoredPicture, File.ReadAllBytes(targetPicture));
        var safetyFolder = Assert.Single(Directory.GetDirectories(target.Paths.Root, "manualstudio.before-restore-assets-*"));
        Assert.Equal(previousPicture, File.ReadAllBytes(Path.Combine(safetyFolder, pictureName)));
        Assert.Contains(target.Machines.List(), m => m.Code == "RESTORED");
    }

    [Fact]
    public void Restore_file_failure_leaves_the_database_and_picture_unchanged()
    {
        var source = NewSite();
        source.Machines.Derive(source.Machines.List().Single().Id, "MUST-NOT-APPEAR", "不应恢复");
        var pictureName = "cszr103c-auto.jpg";
        File.WriteAllBytes(Path.Combine(source.Paths.AssetsDir, pictureName), [4, 3, 2, 1]);
        var zipPath = Path.Combine(source.Paths.Root, "locked.zip");
        source.Backups.Create(zipPath);
        var target = NewSite();
        var targetPicture = Path.Combine(target.Paths.AssetsDir, pictureName);
        var previousPicture = File.ReadAllBytes(targetPicture);

        using (File.Open(targetPicture, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => target.Backups.Restore(zipPath));

        Assert.DoesNotContain(target.Machines.List(), m => m.Code == "MUST-NOT-APPEAR");
        Assert.Equal(previousPicture, File.ReadAllBytes(targetPicture));
        Assert.Empty(Directory.GetFiles(target.Paths.Root, "manualstudio.before-restore-*.db"));
    }
}
