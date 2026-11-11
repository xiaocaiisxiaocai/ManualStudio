using System.Globalization;
using System.IO.Compression;
using System.Text;
using ManualStudio.Core.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data;

/// <summary>
/// Manifest-based backup restore (backup format 2 and later): validates the manifest and every byte before replacing
/// anything. Archives made while the retired automation workflow existed may also hold <c>workflow/</c> files; they are
/// verified like everything else but no longer installed.
/// </summary>
public sealed partial class BackupService
{
    private BackupInfo RestoreManifestBackup(string zipPath, BackupInfo info)
    {
        paths.EnsureCreated();
        if (info.Format > Format)
            throw new InvalidDataException($"这个备份由较新版本的 ManualStudio（{info.AppVersion}）生成，请先升级软件再恢复。");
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
            BackupManifest manifest;
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                if (zip.Entries.Count > 20000)
                    throw new InvalidDataException("备份文件条目过多，已拒绝恢复。");
                var manifestEntry = zip.GetEntry("manifest.json")
                    ?? throw new InvalidDataException("备份缺少 manifest.json，当前数据未更改。");
                using (var reader = new StreamReader(manifestEntry.Open(), Encoding.UTF8))
                    manifest = ManualJson.Deserialize<BackupManifest>(reader.ReadToEnd());
                if (manifest.SchemaVersion != 1)
                    throw new InvalidDataException($"不支持的备份清单版本 {manifest.SchemaVersion}，当前数据未更改。");
                if (zip.Entries.GroupBy(e => e.FullName, StringComparer.Ordinal).Any(g => g.Count() > 1))
                    throw new InvalidDataException("备份中存在重复条目，当前数据未更改。");
                foreach (var entry in zip.Entries)
                    if (!SafeZipPath(entry.FullName))
                        throw new InvalidDataException($"备份包含越界路径：{entry.FullName}");
                var allowed = new HashSet<string>(manifest.Files.Select(f => f.Path), StringComparer.Ordinal)
                    { "backup.json", "manifest.json" };
                if (zip.Entries.Any(e => !allowed.Contains(e.FullName) && e.Name.Length > 0))
                    throw new InvalidDataException("备份包含清单之外的文件，已拒绝恢复。");
                foreach (var item in manifest.Files)
                {
                    if (item.Category is not ("database" or "asset" or "workflow"))
                        throw new InvalidDataException($"未知的备份文件类别：{item.Category}");
                    var entry = zip.GetEntry(item.Path)
                        ?? throw new InvalidDataException($"备份缺少文件：{item.Path}");
                    if (entry.Length != item.Length)
                        throw new InvalidDataException($"备份文件长度不一致：{item.Path}");
                    var target = item.Category switch
                    {
                        "database" when item.Path == DatabaseEntry => stagedDatabase,
                        "asset" when item.Path.StartsWith("assets/", StringComparison.Ordinal) =>
                            Path.Combine(stagedAssets, entry.Name),
                        // Verified, then dropped with the staging directory.
                        "workflow" when item.Path.StartsWith("workflow/", StringComparison.Ordinal) =>
                            Path.Combine(staging, item.Path.Replace('/', Path.DirectorySeparatorChar)),
                        _ => throw new InvalidDataException($"备份文件位置与类别不匹配：{item.Path}"),
                    };
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (File.Exists(target)) throw new InvalidDataException($"备份文件路径重复：{item.Path}");
                    using var output = File.Create(target);
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    using var input = entry.Open();
                    var buffer = new byte[81920];
                    while (true)
                    {
                        var read = input.Read(buffer, 0, buffer.Length);
                        if (read == 0) break;
                        output.Write(buffer, 0, read);
                        sha.TransformBlock(buffer, 0, read, null, 0);
                    }
                    sha.TransformFinalBlock([], 0, 0);
                    if (!string.Equals(Convert.ToHexStringLower(sha.Hash!), item.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"备份文件哈希不一致：{item.Path}");
                }
            }
            ValidateDatabase(stagedDatabase, info);

            foreach (var file in Directory.Exists(stagedAssets) ? Directory.GetFiles(stagedAssets) : [])
            {
                var data = File.ReadAllBytes(file);
                var target = Path.Combine(paths.AssetsDir, Path.GetFileName(file));
                if (File.Exists(target) && AssetsEqual(target, data)) continue;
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

            if (hadDatabase) Copy(paths.DatabasePath, safety);
            SqliteConnection.ClearAllPools();
            if (hadDatabase) File.Replace(stagedDatabase, paths.DatabasePath, null, ignoreMetadataErrors: true);
            else File.Move(stagedDatabase, paths.DatabasePath);
            databaseReplaced = true;
            foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
                if (File.Exists(paths.DatabasePath + suffix)) File.Delete(paths.DatabasePath + suffix);

            paths.EnsureCreated();
            Log.LogInformation("已从带清单的备份 {File} 恢复（{Date}，ManualStudio {Version}），补回图片 {Pictures} 张",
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
                    }
                    else if (!hadDatabase && File.Exists(paths.DatabasePath))
                        File.Delete(paths.DatabasePath);
                }
            }
            catch (Exception ex) { rollbackErrors.Add(ex); }
            foreach (var swap in assetSwaps.AsEnumerable().Reverse())
            {
                try
                {
                    if (swap.NewMoved && File.Exists(swap.Target)) File.Delete(swap.Target);
                    if (swap.PreviousMoved && swap.Previous is not null && File.Exists(swap.Previous))
                        File.Move(swap.Previous, swap.Target);
                }
                catch (Exception ex) { rollbackErrors.Add(ex); }
            }
            if (rollbackErrors.Count > 0)
                throw new AggregateException("备份恢复失败，自动回退也未能完整完成；恢复前的数据库和文件副本已保留。",
                    new[] { restoreError }.Concat(rollbackErrors));
            throw;
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (IOException ex) { Log.LogWarning(ex, "清理恢复暂存目录失败：{Directory}", Path.GetFileName(staging)); }
        }
    }

    private static bool SafeZipPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('/') || name.Contains('\\') || name.Contains(':')) return false;
        var parts = name.Split('/');
        return parts.All(p => p.Length > 0 && p != "." && p != "..");
    }

    private static bool AssetsEqual(string path, byte[] data)
    {
        if (new FileInfo(path).Length != data.Length) return false;
        using var stream = File.OpenRead(path);
        return System.Security.Cryptography.SHA256.HashData(stream)
            .SequenceEqual(System.Security.Cryptography.SHA256.HashData(data));
    }
}
