using System.Globalization;
using System.IO.Compression;
using System.Text;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data;

/// <summary>
/// Manifest-based backup restore (backup format 2 and later): validates the manifest, every byte and every workflow
/// reference before replacing anything.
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
        var stagedWorkflow = Path.Combine(staging, "workflow");
        var safety = Path.Combine(paths.Root, $"manualstudio.before-restore-{stamp}.db");
        var safetyAssets = Path.Combine(paths.Root, $"manualstudio.before-restore-assets-{stamp}");
        var safetyWorkflow = Path.Combine(paths.Root, $"manualstudio.before-restore-workflow-{stamp}");
        var hadDatabase = File.Exists(paths.DatabasePath);
        var databaseReplaced = false;
        var workflowMoved = false;
        var workflowInstalled = false;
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
            // A database-only backup (daily auto backup) carries no workflow payload: the active workflow directory must be
            // kept, and every path the restored database references has to exist there already. Refusing before any swap
            // is the only safe outcome; silently installing an empty directory left dangling references behind.
            var workflowPayload = info.WorkflowFiles > 0 && Directory.Exists(stagedWorkflow)
                && Directory.EnumerateFiles(stagedWorkflow, "*", SearchOption.AllDirectories).Any();
            var workflowRoot = workflowPayload ? stagedWorkflow : paths.WorkflowDir;
            var missing = MissingWorkflowReferences(stagedDatabase, workflowRoot);
            if (missing.Count > 0)
                throw new InvalidDataException(
                    $"备份引用的工作流文件在当前数据目录中缺失（{missing.Count} 个），已拒绝恢复：{string.Join("、", missing.Take(3))}");

            foreach (var file in Directory.Exists(stagedAssets) ? Directory.GetFiles(stagedAssets) : [])
            {
                var data = File.ReadAllBytes(file);
                var target = Path.Combine(paths.AssetsDir, Path.GetFileName(file));
                if (File.Exists(target) && AssetsEqual(target, data)) continue;
                var previous = File.Exists(target) ? Path.Combine(safetyAssets, Path.GetFileName(file)) : null;
                assetSwaps.Add(new RestoreAsset(file, target, previous));
            }
            Directory.CreateDirectory(stagedWorkflow);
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

            if (workflowPayload)
            {
                if (Directory.Exists(paths.WorkflowDir))
                {
                    Directory.Move(paths.WorkflowDir, safetyWorkflow);
                    workflowMoved = true;
                }
                Directory.Move(stagedWorkflow, paths.WorkflowDir);
                workflowInstalled = true;
            }
            paths.EnsureCreated();
            PauseWorkflowTasksAfterRestore();
            Log.LogInformation("已从带清单的备份 {File} 恢复（{Date}，ManualStudio {Version}），工作流文件 {Files} 个",
                Path.GetFileName(zipPath), info.CreatedAt, info.AppVersion, info.WorkflowFiles);
            return info;
        }
        catch (Exception restoreError)
        {
            var rollbackErrors = new List<Exception>();
            try
            {
                SqliteConnection.ClearAllPools();
                if (workflowInstalled && Directory.Exists(paths.WorkflowDir))
                    Directory.Delete(paths.WorkflowDir, recursive: true);
                if (workflowMoved && Directory.Exists(safetyWorkflow))
                    Directory.Move(safetyWorkflow, paths.WorkflowDir);
            }
            catch (Exception ex) { rollbackErrors.Add(ex); }
            try
            {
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

    /// <summary>
    /// Every workflow reference the restored database still points at must exist in the directory that will be active after
    /// the swap <b>and</b> still hash to the value the database recorded. Checking only existence let a corrupted prepared
    /// DOCX or source blob pass the precheck and become the active data.
    /// </summary>
    private static List<string> MissingWorkflowReferences(string databasePath, string workflowRoot)
    {
        var missing = new List<string>();
        if (!File.Exists(databasePath) || !Directory.Exists(workflowRoot)) return missing;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();

        bool HasTable(string name)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
            command.Parameters.AddWithValue("$name", name);
            return Convert.ToInt64(command.ExecuteScalar()) > 0;
        }

        List<(string First, string? Second, long? Length)> Rows(string sql)
        {
            var values = new List<(string, string?, long?)>();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0) || reader.GetString(0) is not { Length: > 0 } first) continue;
                var second = reader.FieldCount > 1 && !reader.IsDBNull(1) ? reader.GetString(1) : null;
                long? length = reader.FieldCount > 2 && !reader.IsDBNull(2) ? reader.GetInt64(2) : null;
                values.Add((first, second, length));
            }
            return values;
        }

        List<(string First, string? Second, string? Third, string? Fourth)> Rows4(string sql)
        {
            var values = new List<(string, string?, string?, string?)>();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0) || reader.GetString(0) is not { Length: > 0 } first) continue;
                string? Cell(int index) => reader.FieldCount > index && !reader.IsDBNull(index) && reader.GetString(index) is { Length: > 0 } value
                    ? value
                    : null;
                values.Add((first, Cell(1), Cell(2), Cell(3)));
            }
            return values;
        }

        // Sources are content addressed: the bytes must still hash to the recorded value, not merely exist.
        if (HasTable("SourceBlobs"))
            foreach (var (hash, _, length) in Rows("SELECT Hash, RelativePath, Length FROM SourceBlobs"))
            {
                if (hash.Length < 2) continue;
                var directory = Path.Combine(workflowRoot, "sources", hash[..2]);
                var file = Directory.Exists(directory)
                    ? Directory.EnumerateFiles(directory, hash + ".*").FirstOrDefault()
                    : null;
                if (file is null)
                {
                    missing.Add($"workflow/sources/{hash[..2]}/{hash}");
                    continue;
                }
                if (length is long expectedLength && new FileInfo(file).Length != expectedLength)
                    missing.Add($"workflow/sources/{hash[..2]}/{hash}（长度不符）");
                else if (!string.Equals(ByteHash.Sha256File(file), hash, StringComparison.OrdinalIgnoreCase))
                    missing.Add($"workflow/sources/{hash[..2]}/{hash}（哈希不符）");
            }

        // A review package that is still open needs its prepared DOCX in the same tree it will be published from.
        if (HasTable("ReviewPackages"))
            foreach (var (artifactsJson, _, _) in Rows(
                         "SELECT ArtifactsJson, PackageHash, RowVersion FROM ReviewPackages WHERE Status IN ('Ready','Preparing')"))
            {
                List<ReviewArtifactDto> artifacts;
                try { artifacts = System.Text.Json.JsonSerializer.Deserialize<List<ReviewArtifactDto>>(artifactsJson) ?? []; }
                catch (System.Text.Json.JsonException) { continue; }
                foreach (var artifact in artifacts)
                    if (StagedPathProblem(workflowRoot, artifact.StagedRelativePath, artifact.BlobHash) is { } path) missing.Add(path);
            }

        // Review manifests, plans, QA reports and snapshots are content-addressed blobs too. Checking only the prepared
        // DOCX let a restore succeed with a corrupted snapshot, which then broke review history or publication.
        if (HasTable("ReviewPackages"))
            foreach (var (artifactsJson, preparedHash, planHash, qaHash) in Rows4(
                         "SELECT ArtifactsJson, PreparedArtifactManifestBlobHash, PublicationPlanBlobHash, QaManifestBlobHash FROM ReviewPackages"))
            {
                if (BlobProblem(workflowRoot, "review-artifacts", preparedHash) is { } preparedPath)
                    missing.Add(preparedPath);
                if (BlobProblem(workflowRoot, "review-plan", planHash) is { } planPath)
                    missing.Add(planPath);
                if (BlobProblem(workflowRoot, "review-qa", qaHash) is { } qaPath)
                    missing.Add(qaPath);
                List<ReviewArtifactDto> artifacts;
                try { artifacts = System.Text.Json.JsonSerializer.Deserialize<List<ReviewArtifactDto>>(artifactsJson) ?? []; }
                catch (System.Text.Json.JsonException) { continue; }
                foreach (var artifact in artifacts)
                    if (BlobProblem(workflowRoot, "review-snapshot", artifact.SnapshotBlobHash) is { } path)
                        missing.Add(path);
            }

        // Unfinished publication attempts still need the approved staged bytes to finish or be reconciled.
        if (HasTable("PublicationArtifacts") && HasTable("PublicationAttempts"))
            foreach (var (staged, approvedHash, _) in Rows("""
                         SELECT a.StagedRelativePath, a.ApprovedArtifactHash, a.Length FROM PublicationArtifacts a
                         JOIN PublicationAttempts t ON t.Id = a.AttemptId
                         WHERE t.Status IN ('Staged','DbCommitted','RecoveryRequired')
                         """))
                if (StagedPathProblem(workflowRoot, staged, approvedHash) is { } path) missing.Add(path);

        return missing.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? BlobProblem(string workflowRoot, string category, string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash)) return null;
        if (hash.Length < 2) return $"workflow/blobs/{category}/{hash}（哈希无效）";
        var relative = Path.Combine("blobs", category, hash[..2], hash + ".json");
        var full = Path.Combine(workflowRoot, relative);
        var display = "workflow/" + relative.Replace('\\', '/');
        if (!File.Exists(full)) return display;
        return string.Equals(ByteHash.Sha256File(full), hash, StringComparison.OrdinalIgnoreCase)
            ? null
            : display + "（哈希不符）";
    }

    private static string? StagedPathProblem(string workflowRoot, string stagedRelative, string? expectedHash)
    {
        if (string.IsNullOrWhiteSpace(stagedRelative)) return null;
        var normalized = stagedRelative.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized)) return null;
        var relative = normalized.StartsWith("workflow" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? normalized[("workflow".Length + 1)..]
            : normalized;
        var full = Path.Combine(workflowRoot, relative);
        if (!File.Exists(full)) return stagedRelative;
        if (string.IsNullOrWhiteSpace(expectedHash)) return null;
        return string.Equals(ByteHash.Sha256File(full), expectedHash, StringComparison.OrdinalIgnoreCase)
            ? null
            : stagedRelative + "（哈希不符）";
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

    private void PauseWorkflowTasksAfterRestore()
    {
        try
        {
            using var db = factory.Create();
            db.Database.ExecuteSqlRaw("UPDATE WorkPackages SET Status = 'Paused', UpdatedAtUtc = UpdatedAtUtc, RowVersion = RowVersion + 1 WHERE Status IN ('Running','Publishing','AwaitingReview')");
            db.Database.ExecuteSqlRaw("UPDATE AutomationRuns SET Status = 'Paused', LeaseOwner = NULL, LeaseExpiresAtUtc = NULL, RowVersion = RowVersion + 1 WHERE Status = 'Running'");
        }
        catch (SqliteException)
        {
            // Older databases do not have workflow tables; nothing to pause.
        }
    }
}
