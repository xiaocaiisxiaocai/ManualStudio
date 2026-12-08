using System.IO.Compression;
using System.Text.Json;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data.Services;

/// <summary>Summary of one asset garbage-collection scan or cleanup pass.</summary>
public sealed record AssetGcReport(
    int ScannedFiles,
    int ReferencedFiles,
    int DeletedFiles,
    long DeletedBytes,
    int SkippedRecent,
    int CleanedTempFiles,
    int CleanedCalloutFiles = 0,
    bool AbortedOnError = false,
    string? Error = null);

/// <summary>
/// Safely removes unreferenced asset files, interrupted <c>.asset-*.tmp</c> staging files, and expired export callout
/// caches on explicit user request. Protects assets referenced by live modules, historical revisions, released snapshots,
/// cover logo settings, and daily database-only auto-backups in <c>backups/</c>. Fails closed: if any database row,
/// snapshot, or auto-backup fails to deserialize, zero files are deleted.
/// </summary>
public sealed class AssetGarbageCollector(AppPaths paths, DataContextFactory factory)
{
    private static readonly ILogger Log = AppLog.For("Assets");

    /// <summary>Default protection window so newly imported, not-yet-saved assets are never deleted.</summary>
    public static readonly TimeSpan DefaultGracePeriod = TimeSpan.FromHours(24);

    /// <summary>Interrupted atomic write staging files older than this are safe to remove.</summary>
    public static readonly TimeSpan TempFileMaxAge = TimeSpan.FromHours(1);

    /// <summary>Export callout preview cache entries older than this are regenerated on demand.</summary>
    public static readonly TimeSpan CalloutCacheMaxAge = TimeSpan.FromDays(7);

    public static string DefaultCalloutCacheDir => Path.Combine(Path.GetTempPath(), "ManualStudio", "callouts");

    /// <summary>Dry-run scan reporting what would be reclaimed without deleting any file.</summary>
    public AssetGcReport Preview(TimeSpan? gracePeriod = null, DateTime? nowUtc = null, string? calloutCacheDir = null,
        CancellationToken cancellationToken = default)
        => Execute(dryRun: true, gracePeriod ?? DefaultGracePeriod, nowUtc ?? DateTime.UtcNow,
            calloutCacheDir ?? DefaultCalloutCacheDir, cancellationToken);

    /// <summary>Deletes expired unreferenced assets, stale temp files, and expired callout caches.</summary>
    public AssetGcReport Collect(TimeSpan? gracePeriod = null, DateTime? nowUtc = null, string? calloutCacheDir = null,
        CancellationToken cancellationToken = default)
        => Execute(dryRun: false, gracePeriod ?? DefaultGracePeriod, nowUtc ?? DateTime.UtcNow,
            calloutCacheDir ?? DefaultCalloutCacheDir, cancellationToken);

    private AssetGcReport Execute(bool dryRun, TimeSpan gracePeriod, DateTime nowUtc, string calloutCacheDir,
        CancellationToken cancellationToken)
    {
        using var _ = DataMaintenanceGate.Enter(paths.Root);
        cancellationToken.ThrowIfCancellationRequested();

        HashSet<string> referenced;
        try
        {
            referenced = CollectReferencedAssets(cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or SqliteException
            or InvalidOperationException or IOException or NotSupportedException or FormatException)
        {
            Log.LogWarning(ex, "资产引用扫描未通过，为避免误删已中止本次清理");
            return new AssetGcReport(0, 0, 0, 0, 0, 0, 0, AbortedOnError: true, Error: ex.Message);
        }

        var scanned = 0;
        var referencedOnDisk = 0;
        var deletedFiles = 0;
        var deletedBytes = 0L;
        var skippedRecent = 0;
        var cleanedTemp = 0;

        if (Directory.Exists(paths.AssetsDir))
        {
            foreach (var file in Directory.EnumerateFiles(paths.AssetsDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    if (!info.Exists) continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var latestUtc = info.LastWriteTimeUtc > info.CreationTimeUtc ? info.LastWriteTimeUtc : info.CreationTimeUtc;
                var age = nowUtc - latestUtc;

                if (name.StartsWith(".asset-", StringComparison.OrdinalIgnoreCase))
                {
                    if (age >= TempFileMaxAge)
                    {
                        if (dryRun || TryDeleteFile(file))
                            cleanedTemp++;
                    }
                    continue;
                }

                scanned++;
                if (referenced.Contains(name))
                {
                    referencedOnDisk++;
                    continue;
                }

                if (gracePeriod > TimeSpan.Zero && age < gracePeriod)
                {
                    skippedRecent++;
                    continue;
                }

                var length = info.Length;
                if (dryRun || TryDeleteFile(file))
                {
                    deletedFiles++;
                    deletedBytes += length;
                }
            }
        }

        var cleanedCallouts = SweepExpiredCache(calloutCacheDir, CalloutCacheMaxAge, nowUtc, dryRun, cancellationToken);

        if (!dryRun && (deletedFiles > 0 || cleanedTemp > 0 || cleanedCallouts > 0))
        {
            Log.LogInformation(
                "资产清理完成：扫描 {Scanned}，引用中 {Referenced}，清理未引用图片 {Deleted} 张（{Bytes} 字节），保留近期 {Recent}，临时文件 {Temp}，标注缓存 {Callouts}",
                scanned, referencedOnDisk, deletedFiles, deletedBytes, skippedRecent, cleanedTemp, cleanedCallouts);
        }

        return new AssetGcReport(scanned, referencedOnDisk, deletedFiles, deletedBytes, skippedRecent, cleanedTemp, cleanedCallouts);
    }

    private HashSet<string> CollectReferencedAssets(CancellationToken cancellationToken)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var db = factory.Create())
            CollectFromContext(db, referenced, cancellationToken);

        // Daily auto-backups contain only the database and rely on assets staying intact in the data folder.
        CollectFromAutoBackups(referenced, cancellationToken);
        return referenced;
    }

    private static void CollectFromContext(ManualStudioDbContext db, HashSet<string> referenced, CancellationToken cancellationToken)
    {
        foreach (var blocks in db.Modules.AsNoTracking().Select(m => m.Blocks))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddBlockAssets(blocks, referenced);
        }

        foreach (var blocks in db.ModuleRevisions.AsNoTracking().Select(r => r.Blocks))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddBlockAssets(blocks, referenced);
        }

        foreach (var content in db.Snapshots.AsNoTracking().Select(s => s.Content))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rendered = ManualSnapshotContent.Deserialize(content);
            foreach (var section in rendered.AllSections())
                AddBlockAssets(section.Blocks, referenced);
        }

        foreach (var value in db.Settings.AsNoTracking()
                     .Where(s => s.Key == SettingKeys.CoverLogo)
                     .Select(s => s.Value))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddAsset(value, referenced);
        }
    }

    private void CollectFromAutoBackups(HashSet<string> referenced, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(paths.BackupsDir))
            return;

        foreach (var archive in Directory.EnumerateFiles(paths.BackupsDir, "自动备份-*.zip"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tempDb = Path.Combine(Path.GetTempPath(), $"ms-gc-autobackup-{Guid.NewGuid():N}.db");
            try
            {
                using (var zip = ZipFile.OpenRead(archive))
                {
                    ArchiveInput.Validate(zip, ArchiveInput.BackupLimit, ArchiveInput.BackupEntryLimit);
                    var dbEntry = zip.GetEntry("manualstudio.db")
                        ?? throw new InvalidDataException($"自动备份「{Path.GetFileName(archive)}」缺少数据库。");
                    ArchiveInput.Extract(dbEntry, tempDb, ArchiveInput.DatabaseLimit);
                }
                CollectFromRawSqlite(tempDb, referenced, cancellationToken);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                TryDeleteSilent(tempDb);
            }
        }
    }

    /// <summary>Reads asset references directly via SQL so older-schema auto-backups are also scanned cleanly without running migrations.</summary>
    private static void CollectFromRawSqlite(string dbPath, HashSet<string> referenced, CancellationToken cancellationToken)
    {
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        using var conn = new SqliteConnection(connStr);
        conn.Open();

        static bool TableExists(SqliteConnection connection, string table)
        {
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name;";
            check.Parameters.AddWithValue("$name", table);
            return check.ExecuteScalar() is not null;
        }

        if (TableExists(conn, "Modules"))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Blocks FROM Modules;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!reader.IsDBNull(0))
                    AddBlockAssets(ManualJson.Deserialize<List<Block>>(reader.GetString(0)), referenced);
            }
        }
        if (TableExists(conn, "ModuleRevisions"))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Blocks FROM ModuleRevisions;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!reader.IsDBNull(0))
                    AddBlockAssets(ManualJson.Deserialize<List<Block>>(reader.GetString(0)), referenced);
            }
        }
        if (TableExists(conn, "Snapshots"))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Content FROM Snapshots;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!reader.IsDBNull(0))
                {
                    var rendered = ManualSnapshotContent.Deserialize(reader.GetString(0));
                    foreach (var section in rendered.AllSections())
                        AddBlockAssets(section.Blocks, referenced);
                }
            }
        }
        if (TableExists(conn, "Settings"))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $key;";
            cmd.Parameters.AddWithValue("$key", SettingKeys.CoverLogo);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!reader.IsDBNull(0))
                    AddAsset(reader.GetString(0), referenced);
            }
        }
    }

    private static void AddBlockAssets(IEnumerable<Block> blocks, HashSet<string> referenced)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ImageBlock image:
                    AddAsset(image.Asset, referenced);
                    break;
                case ScreenBlock screen:
                    AddAsset(screen.Asset, referenced);
                    foreach (var element in screen.Elements)
                        AddAsset(element.ImageAsset, referenced);
                    break;
            }
        }
    }

    private static void AddAsset(string? raw, HashSet<string> referenced)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var fileName = Path.GetFileName(raw.Trim());
        if (fileName.Length > 0)
            referenced.Add(fileName);
    }

    private static int SweepExpiredCache(string directory, TimeSpan maxAge, DateTime nowUtc, bool dryRun,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return 0;
        var count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists) continue;
                    var latestUtc = info.LastWriteTimeUtc > info.CreationTimeUtc ? info.LastWriteTimeUtc : info.CreationTimeUtc;
                    if (nowUtc - latestUtc < maxAge) continue;
                    if (dryRun || TryDeleteFile(file))
                        count++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return count;
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogWarning(ex, "删除未引用文件失败，已跳过：{File}", Path.GetFileName(path));
            return false;
        }
    }

    private static void TryDeleteSilent(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
