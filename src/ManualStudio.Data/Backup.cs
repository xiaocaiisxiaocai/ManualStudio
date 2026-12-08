using System.Globalization;
using System.IO.Compression;
using System.Text;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data;

/// <summary>Describes a backup; written as <c>backup.json</c>.</summary>
public sealed record BackupInfo(int Format, string AppVersion, DateTime CreatedAt, string? LastMigration,
    int Machines, int Manuals, int Modules, int Pictures, bool HasPictures,
    // Backups made while the retired automation workflow existed may carry workflow files; restore skips them.
    int WorkflowFiles = 0);

public sealed record BackupManifestFile(string Path, long Length, string Sha256, string Category);
public sealed record BackupManifest(int SchemaVersion, List<BackupManifestFile> Files);

/// <summary>
/// Backups of all data: a consistent copy of the database (SQLite backup API, safe while the app runs) plus the pictures.
/// A database-only backup is also made automatically once a day, before migrations run.
/// </summary>
public sealed partial class BackupService(AppPaths paths, DataContextFactory factory, string appVersion)
{
    public const int Format = 2;
    public const int AutoBackupsKept = 7;
    private const string AutoPrefix = "自动备份-";
    private const string DatabaseEntry = "manualstudio.db";
    private static readonly ILogger Log = AppLog.For("Backup");

    /// <summary>Full backup: database and every picture.</summary>
    public BackupInfo Create(string zipPath)
    {
        using var _ = DataMaintenanceGate.Enter(paths.Root);
        return Write(zipPath, includePictures: true);
    }

    /// <summary>
    /// Once a day, before the database is touched: a database-only backup in <c>backups/</c>.
    /// Keeps the newest <see cref="AutoBackupsKept"/>; manual asset cleanup scans these archives so their referenced
    /// pictures stay intact. Returns the new file, or null.
    /// </summary>
    public string? AutoBackup(DateTime now)
    {
        using var _ = DataMaintenanceGate.Enter(paths.Root);
        if (!File.Exists(paths.DatabasePath))
            return null;
        Directory.CreateDirectory(paths.BackupsDir);
        var path = Path.Combine(paths.BackupsDir, $"{AutoPrefix}{now:yyyyMMdd}.zip");
        if (File.Exists(path))
            return null;
        Write(path, includePictures: false);
        foreach (var old in Directory.GetFiles(paths.BackupsDir, AutoPrefix + "*.zip").Order(StringComparer.Ordinal).SkipLast(AutoBackupsKept))
            File.Delete(old);
        return path;
    }

    public BackupInfo Inspect(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        ArchiveInput.Validate(zip, ArchiveInput.BackupLimit, ArchiveInput.BackupEntryLimit);
        if (zip.GetEntry("backup.json") is not { } entry || zip.GetEntry(DatabaseEntry) is null)
            throw new InvalidDataException("这不是 ManualStudio 的备份文件（缺少 backup.json 或数据库）。");
        var info = ManualJson.Deserialize<BackupInfo>(ArchiveInput.ReadText(entry, ArchiveInput.BackupJsonLimit));
        if (info.Format > Format)
            throw new InvalidDataException($"这个备份由较新版本的 ManualStudio（{info.AppVersion}）生成，请先升级软件再恢复。");
        return info;
    }

    /// <summary>
    /// Validates and stages the complete backup, then replaces the database and restores its pictures. The current database is first saved as
    /// <c>manualstudio.before-restore-*.db</c>. The app must restart afterwards: open screens hold the old data.
    /// </summary>
    public BackupInfo Restore(string zipPath)
    {
        using var _ = DataMaintenanceGate.Enter(paths.Root);
        var info = Inspect(zipPath);
        // Format 2 and later carry a manifest with per-file hashes; older files only hold the database and pictures.
        if (info.Format >= 2) return RestoreManifestBackup(zipPath, info);
        paths.EnsureCreated();
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var staging = Path.Combine(paths.Root, $".restore-staging-{Guid.NewGuid():N}");
        var stagedDatabase = Path.Combine(staging, DatabaseEntry);
        var stagedAssets = Path.Combine(staging, "assets");
        var safety = Path.Combine(paths.Root, $"manualstudio.before-restore-{stamp}.db");
        var safetyAssets = Path.Combine(paths.Root, $"manualstudio.before-restore-assets-{stamp}");
        var hadDatabase = File.Exists(paths.DatabasePath);
        var databaseReplaced = false;
        var assetSwaps = new List<RestoreAsset>();
        try
        {
            Directory.CreateDirectory(staging);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                ArchiveInput.Validate(zip, ArchiveInput.BackupLimit, ArchiveInput.BackupEntryLimit);
                if (zip.Entries.Count(e => e.FullName == DatabaseEntry) != 1 || zip.Entries.Count(e => e.FullName == "backup.json") != 1)
                    throw new InvalidDataException("备份文件中数据库或清单重复，已拒绝恢复。");
                ArchiveInput.Extract(zip.GetEntry(DatabaseEntry)!, stagedDatabase, ArchiveInput.DatabaseLimit);
                var pictures = zip.Entries.Where(e => e.FullName.StartsWith("assets/", StringComparison.Ordinal) && e.Name.Length > 0).ToList();
                if (pictures.Count != info.Pictures || (!info.HasPictures && pictures.Count > 0))
                    throw new InvalidDataException("备份清单中的图片数量与实际内容不一致，当前数据未更改。");
                if (pictures.Any(e => e.FullName != "assets/" + e.Name)
                    || pictures.GroupBy(e => e.Name, StringComparer.Ordinal).Any(g => g.Count() > 1))
                    throw new InvalidDataException("备份文件中的图片路径不正确或有重复文件。");
                if (pictures.Count > 0)
                    Directory.CreateDirectory(stagedAssets);
                foreach (var picture in pictures)
                    ArchiveInput.Extract(picture, Path.Combine(stagedAssets, picture.Name), ArchiveInput.AssetLimit);
            }

            ValidateDatabase(stagedDatabase, info);

            foreach (var file in Directory.Exists(stagedAssets) ? Directory.GetFiles(stagedAssets) : [])
            {
                var target = Path.Combine(paths.AssetsDir, Path.GetFileName(file));
                if (File.Exists(target) && FilesEqual(target, file))
                    continue;
                var previous = File.Exists(target) ? Path.Combine(safetyAssets, Path.GetFileName(file)) : null;
                assetSwaps.Add(new RestoreAsset(file, target, previous));
            }

            foreach (var swap in assetSwaps)
            {
                if (swap.Previous is not null)
                {
                    Directory.CreateDirectory(safetyAssets);
                    File.Move(swap.Target, swap.Previous);
                    swap.PreviousMoved = true;
                }
                File.Move(swap.Staged, swap.Target);
                swap.NewMoved = true;
            }

            if (hadDatabase)
                Copy(paths.DatabasePath, safety);
            SqliteConnection.ClearAllPools();
            if (hadDatabase)
                File.Replace(stagedDatabase, paths.DatabasePath, null, ignoreMetadataErrors: true);
            else
                File.Move(stagedDatabase, paths.DatabasePath);
            databaseReplaced = true;
            if (File.Exists(safety))
                Log.LogInformation("恢复前已保存当前数据库：{File}", Path.GetFileName(safety));
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                if (File.Exists(paths.DatabasePath + suffix))
                    File.Delete(paths.DatabasePath + suffix);

            Log.LogInformation("已从 {File} 恢复（{Date} 的备份，ManualStudio {Version}），补回图片 {Pictures} 张",
                Path.GetFileName(zipPath), info.CreatedAt, info.AppVersion, assetSwaps.Count);
            return info;
        }
        catch (Exception restoreError)
        {
            var rollbackErrors = new List<Exception>();
            try
            {
                SqliteConnection.ClearAllPools();
                if (databaseReplaced)
                {
                    if (hadDatabase && File.Exists(safety))
                    {
                        var rollback = paths.DatabasePath + ".rollback-staged";
                        File.Copy(safety, rollback, overwrite: true);
                        File.Replace(rollback, paths.DatabasePath, null, ignoreMetadataErrors: true);
                        CleanupSidecars(paths.DatabasePath);
                    }
                    else if (!hadDatabase && File.Exists(paths.DatabasePath))
                    {
                        File.Delete(paths.DatabasePath);
                        CleanupSidecars(paths.DatabasePath);
                    }
                }
            }
            catch (Exception ex)
            {
                rollbackErrors.Add(ex);
            }
            foreach (var swap in assetSwaps.AsEnumerable().Reverse())
            {
                try
                {
                    if (swap.NewMoved && File.Exists(swap.Target))
                        File.Delete(swap.Target);
                    if (swap.PreviousMoved && swap.Previous is not null && File.Exists(swap.Previous))
                        File.Move(swap.Previous, swap.Target);
                }
                catch (Exception ex)
                {
                    rollbackErrors.Add(ex);
                }
            }
            try
            {
                if (Directory.Exists(safetyAssets) && !Directory.EnumerateFileSystemEntries(safetyAssets).Any())
                    Directory.Delete(safetyAssets);
            }
            catch (Exception ex)
            {
                rollbackErrors.Add(ex);
            }
            if (rollbackErrors.Count > 0)
                throw new AggregateException("备份恢复失败，自动回退也未能完整完成；恢复前的数据库和图片副本已保留。",
                    new[] { restoreError }.Concat(rollbackErrors));
            throw;
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
            catch (IOException ex)
            {
                Log.LogWarning(ex, "清理恢复暂存目录失败：{Directory}", Path.GetFileName(staging));
            }
        }

    }

    private static bool FilesEqual(string first, string second) =>
        new FileInfo(first).Length == new FileInfo(second).Length && Sha256File(first) == Sha256File(second);

    private void ValidateDatabase(string database, BackupInfo info)
    {
        using var check = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        check.Open();
        using (var integrity = check.CreateCommand())
        {
            integrity.CommandText = "PRAGMA integrity_check";
            if (integrity.ExecuteScalar() as string != "ok")
                throw new InvalidDataException("备份中的数据库未通过完整性检查，当前数据未更改。");
        }
        var applied = new List<string>();
        using (var command = check.CreateCommand())
        {
            command.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory";
            using var rows = command.ExecuteReader();
            while (rows.Read())
                applied.Add(rows.GetString(0));
        }
        using var db = factory.Create();
        if (applied.Except(db.Database.GetMigrations()).Any())
            throw new InvalidDataException($"这个备份来自较新版本的 ManualStudio（{info.AppVersion}），请先升级软件再恢复。");
    }

    private sealed class RestoreAsset(string staged, string target, string? previous)
    {
        public string Staged { get; } = staged;
        public string Target { get; } = target;
        public string? Previous { get; } = previous;
        public bool PreviousMoved { get; set; }
        public bool NewMoved { get; set; }
    }

    private BackupInfo Write(string zipPath, bool includePictures)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"ms-backup-{Guid.NewGuid():N}.db");
        var building = zipPath + ".building-" + Guid.NewGuid().ToString("N");
        try
        {
            Copy(paths.DatabasePath, temp);
            var pictures = includePictures && Directory.Exists(paths.AssetsDir)
                ? Directory.GetFiles(paths.AssetsDir)
                    .Where(file => !Path.GetFileName(file).StartsWith(".asset-", StringComparison.OrdinalIgnoreCase))
                    .ToArray()
                : [];
            var info = Describe(temp, pictures.Length, includePictures);
            // Build the zip beside the target and swap it in, so a failure mid-way cannot destroy the previous backup.
            using (var zip = ZipFile.Open(building, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("backup.json").Open(), new UTF8Encoding(false)))
                    writer.Write(ManualJson.Serialize(info, indented: true));
                var manifest = new BackupManifest(1, []);
                zip.CreateEntryFromFile(temp, DatabaseEntry, CompressionLevel.Optimal);
                manifest.Files.Add(new BackupManifestFile(DatabaseEntry, new FileInfo(temp).Length,
                    Sha256File(temp), "database"));
                foreach (var picture in pictures)
                {
                    var entryName = "assets/" + Path.GetFileName(picture);
                    zip.CreateEntryFromFile(picture, entryName, CompressionLevel.NoCompression);
                    manifest.Files.Add(new BackupManifestFile(entryName, new FileInfo(picture).Length,
                        Sha256File(picture), "asset"));
                }
                using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
                    writer.Write(ManualJson.Serialize(manifest, indented: true));
            }
            // Do not replace a good backup with one this version would refuse to restore.
            using (var completed = ZipFile.OpenRead(building))
                ArchiveInput.Validate(completed, ArchiveInput.BackupLimit, ArchiveInput.BackupEntryLimit);
            File.Move(building, zipPath, overwrite: true);
            Log.LogInformation("备份 {File}：机型 {Machines}，手册 {Manuals}，模块 {Modules}，图片 {Pictures}", Path.GetFileName(zipPath),
                info.Machines, info.Manuals, info.Modules, info.Pictures);
            return info;
        }
        finally
        {
            File.Delete(temp);
            if (File.Exists(building)) File.Delete(building);
        }
    }

    /// <summary>Consistent copy of a SQLite database, including what is still in its write-ahead log.</summary>
    private static void Copy(string source, string target)
    {
        var fromString = new SqliteConnectionStringBuilder { DataSource = source, Pooling = false }.ToString();
        var toString = new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var from = new SqliteConnection(fromString);
                using var to = new SqliteConnection(toString);
                from.Open();
                to.Open();
                using (var cmd = from.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA busy_timeout = 5000;";
                    cmd.ExecuteNonQuery();
                }
                from.BackupDatabase(to);
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < 5)
            {
                if (File.Exists(target))
                    File.Delete(target);
                CleanupSidecars(target);
                Thread.Sleep(attempt * 100);
            }
        }
    }

    private static void CleanupSidecars(string databasePath)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var sidecar = databasePath + suffix;
            if (File.Exists(sidecar))
                File.Delete(sidecar);
        }
    }

    /// <summary>Counts read straight from the copy, so an old schema (before migrations) works too.</summary>
    internal static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private BackupInfo Describe(string database, int pictures, bool hasPictures)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        connection.Open();
        int Count(string table)
        {
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
                return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            catch (SqliteException)
            {
                return 0;
            }
        }
        string? last = null;
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC LIMIT 1";
            last = command.ExecuteScalar() as string;
        }
        catch (SqliteException)
        {
        }
        return new BackupInfo(Format, appVersion, DateTime.Now, last, Count("Machines"), Count("Manuals"), Count("Modules"), pictures, hasPictures);
    }
}
