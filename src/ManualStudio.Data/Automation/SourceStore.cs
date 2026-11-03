using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Review;
using ManualStudio.Automation.Contracts.Sources;
using ManualStudio.Core.Content;
using ManualStudio.Import;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Automation;

/// <summary>
/// Content-addressed, read-only source store. The original bytes are never modified; repeated content
/// reuses the same blob and revision. Files live under the data root, never in a system temp folder.
/// </summary>
public sealed class SourceStore(DataContextFactory factory, AppPaths paths) : ISourceStore
{
    private const long MaxBytes = 256L * 1024 * 1024;
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".docm", ".txt", ".csv", ".tsv", ".xlsx", ".xlsm", ".pdf", ".png", ".jpg", ".jpeg", ".bmp",
    };

    public async Task<CommandResult<SourceRevisionSummary>> StoreAsync(Guid workPackageId, string displayName,
        SourceRole role, string mediaType, Stream content, SourcePrivacyClass privacy,
        string declaredAuthorityScopeJson, ActorContext actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return Fail("显示名称不能为空。");
        if (privacy == SourcePrivacyClass.SecretNeverSend)
            return Fail("密钥或永不外发的材料不能作为制册来源保存。", AutomationErrorCodes.SourceRestricted);
        var extension = Path.GetExtension(displayName);
        if (!AllowedExtensions.Contains(extension))
            return Fail($"不支持的文件类型：{extension}。", AutomationErrorCodes.SourceUnsupported);

        await using var db = factory.Create();
        if (!await db.WorkPackages.AnyAsync(p => p.Id == workPackageId, ct))
            return Fail("找不到任务。", AutomationErrorCodes.NotFound);

        Directory.CreateDirectory(paths.SourcesDir);
        var temp = Path.Combine(paths.StagingDir, "source-" + Guid.NewGuid().ToString("N") + ".part");
        Directory.CreateDirectory(paths.StagingDir);
        long length = 0;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                while (true)
                {
                    var read = await content.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    length += read;
                    if (length > MaxBytes)
                        return Fail("来源文件超过 256 MB 限制。", AutomationErrorCodes.SourceInvalid);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            var hash = ByteHash.Sha256File(temp);
            var relative = Path.Combine("workflow", "sources", hash[..2], hash + extension.ToLowerInvariant());
            var final = SafePath(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            if (File.Exists(final))
            {
                File.Delete(temp);
                if (new FileInfo(final).Length != length)
                    return Fail("内容寻址文件长度不一致，拒绝复用损坏的 blob。", AutomationErrorCodes.EvidenceHashMismatch);
            }
            else
            {
                try
                {
                    File.Move(temp, final);
                }
                catch (IOException) when (File.Exists(final))
                {
                    File.Delete(temp);
                }
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var blob = await db.SourceBlobs.SingleOrDefaultAsync(b => b.Hash == hash, ct);
            if (blob is null)
            {
                blob = new SourceBlobRow
                {
                    Hash = hash, RelativePath = final, Length = length,
                    MediaType = mediaType, CreatedAtUtc = DateTime.UtcNow,
                };
                db.SourceBlobs.Add(blob);
            }

            var reuse = await FindReusableRevision(db, workPackageId, hash, role, privacy, declaredAuthorityScopeJson, ct);
            if (reuse is not null)
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return CommandResult<SourceRevisionSummary>.Already(await SummaryAsync(db, reuse.Value.Revision, reuse.Value.Artifact, false, ct));
            }

            var artifact = await db.SourceArtifacts
                .Where(a => a.WorkPackageId == workPackageId && a.DisplayName == displayName && a.ArchivedAtUtc == null)
                .OrderByDescending(a => a.CreatedAtUtc)
                .FirstOrDefaultAsync(ct);
            if (artifact is null)
            {
                artifact = new SourceArtifactRow
                {
                    WorkPackageId = workPackageId,
                    DisplayName = displayName,
                    Kind = role.ToString(),
                    CreatedAtUtc = DateTime.UtcNow,
                };
                db.SourceArtifacts.Add(artifact);
            }

            var lastRevision = await db.SourceRevisions
                .Where(r => r.SourceArtifactId == artifact.Id)
                .MaxAsync(r => (int?)r.RevisionNo, ct);
            var revisionNo = (lastRevision ?? 0) + 1;
            var revision = new SourceRevisionRow
            {
                SourceArtifactId = artifact.Id,
                RevisionNo = revisionNo,
                BlobHash = hash,
                ByteLength = length,
                MediaType = mediaType,
                SourceRole = role.ToString(),
                ParserVersion = "",
                PrivacyClass = privacy.ToString(),
                DeclaredAuthorityScopeJson = declaredAuthorityScopeJson,
                CreatedAtUtc = DateTime.UtcNow,
            };
            db.SourceRevisions.Add(revision);
            artifact.CurrentRevisionId = revision.Id;
            await db.SaveChangesAsync(ct);

            await UpdateSourceSetHashAsync(db, workPackageId, ct);
            await AppendEventAsync(db, workPackageId, "source.added",
                $"已添加来源「{displayName}」（{length:N0} 字节，SHA-256 {hash[..12]}…）", revision.Id, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return CommandResult<SourceRevisionSummary>.Ok(await SummaryAsync(db, revision, artifact, true, ct));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CommandResult<SourceRevisionSummary>.Permanent(AutomationErrorCodes.SourceInvalid, "保存来源文件失败：" + ex.Message);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public async Task<CommandResult<SourceRevisionSummary>> GetRevisionAsync(Guid revisionId, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var row = await (from rev in db.SourceRevisions.AsNoTracking()
                         join art in db.SourceArtifacts.AsNoTracking() on rev.SourceArtifactId equals art.Id
                         where rev.Id == revisionId
                         select new { rev, art }).SingleOrDefaultAsync(ct);
        return row is null
            ? CommandResult<SourceRevisionSummary>.Rejected(AutomationErrorCodes.NotFound, "找不到来源修订。")
            : CommandResult<SourceRevisionSummary>.Ok(await SummaryAsync(db, row.rev, row.art, false, ct));
    }

    public async Task<CommandResult<string>> ReadBlobTextAsync(Guid revisionId, CancellationToken ct = default)
    {
        await using var db = factory.Create();
        var row = await (from rev in db.SourceRevisions.AsNoTracking()
                         join blob in db.SourceBlobs.AsNoTracking() on rev.BlobHash equals blob.Hash
                         join art in db.SourceArtifacts.AsNoTracking() on rev.SourceArtifactId equals art.Id
                         where rev.Id == revisionId
                         select new { rev, blob, art }).SingleOrDefaultAsync(ct);
        if (row is null) return CommandResult<string>.Rejected(AutomationErrorCodes.NotFound, "找不到来源修订。");
        var path = SafePath(row.blob.RelativePath, absolute: true);
        if (!File.Exists(path))
            return CommandResult<string>.Permanent(AutomationErrorCodes.EvidenceMissing, "来源 blob 文件缺失。");
        try
        {
            var text = DocumentText.Extract(path);
            return CommandResult<string>.Ok(text);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
        {
            return CommandResult<string>.Rejected(AutomationErrorCodes.SourceUnsupported, "该来源不能直接作为文本读取：" + ex.Message);
        }
    }

    public string SafePath(string relative, bool absolute = false)
    {
        var root = Path.GetFullPath(absolute ? paths.Root : paths.Root);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("来源路径越出数据根目录。");
        return full;
    }

    /// <summary>
    /// Identical bytes are only reused for the same role, privacy class and declared authority scope. Re-importing the same
    /// file as Restricted never inherits an earlier Normal revision, so the outbound filtering decision cannot be lowered.
    /// </summary>
    private static async Task<(SourceRevisionRow Revision, SourceArtifactRow Artifact)?> FindReusableRevision(
        ManualStudioDbContext db, Guid workPackageId, string hash, SourceRole role, SourcePrivacyClass privacy,
        string declaredAuthorityScopeJson, CancellationToken ct)
    {
        var privacyKey = privacy.ToString();
        var authority = string.IsNullOrWhiteSpace(declaredAuthorityScopeJson) ? "{}" : declaredAuthorityScopeJson;
        var rows = await (from rev in db.SourceRevisions
                          join art in db.SourceArtifacts on rev.SourceArtifactId equals art.Id
                          where art.WorkPackageId == workPackageId && rev.BlobHash == hash
                                && rev.SourceRole == role.ToString() && art.ArchivedAtUtc == null
                                && rev.PrivacyClass == privacyKey
                                && rev.DeclaredAuthorityScopeJson == authority
                          orderby rev.CreatedAtUtc descending
                          select new { rev, art }).FirstOrDefaultAsync(ct);
        return rows is null ? null : (rows.rev, rows.art);
    }

    private static async Task UpdateSourceSetHashAsync(ManualStudioDbContext db, Guid workPackageId, CancellationToken ct)
    {
        var sources = await (from art in db.SourceArtifacts
                             join rev in db.SourceRevisions on art.CurrentRevisionId equals rev.Id
                             where art.WorkPackageId == workPackageId
                             select new { ArtifactId = art.Id, RevisionId = rev.Id, rev.RevisionNo, rev.SourceRole, rev.BlobHash }).ToListAsync(ct);
        var summaries = sources.Select(s => (s.ArtifactId, s.RevisionId, s.RevisionNo, s.SourceRole, s.BlobHash));
        var hash = TaskStore.SourceSetHash(summaries);
        var wp = await db.WorkPackages.SingleAsync(p => p.Id == workPackageId, ct);
        wp.SourceSetHash = hash;
        wp.UpdatedAtUtc = DateTime.UtcNow;
        wp.RowVersion++;
        // A package prepared from the previous source set can no longer be published; make that visible immediately
        // instead of only when someone tries to approve it.
        if (wp.CurrentDraftRevisionId is Guid revisionId)
            await db.ReviewPackages
                .Where(p => p.DraftRevisionId == revisionId
                            && (p.Status == nameof(ReviewPackageStatus.Ready) || p.Status == nameof(ReviewPackageStatus.Preparing)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, nameof(ReviewPackageStatus.Stale))
                    .SetProperty(p => p.RowVersion, p => p.RowVersion + 1), ct);
    }

    private static async Task AppendEventAsync(ManualStudioDbContext db, Guid workPackageId, string type, string message,
        Guid revisionId, CancellationToken ct)
    {
        var sequence = await db.TaskEvents.Where(e => e.WorkPackageId == workPackageId).MaxAsync(e => (long?)e.Sequence, ct) ?? 0;
        var wp = await db.WorkPackages.AsNoTracking().SingleAsync(p => p.Id == workPackageId, ct);
        db.TaskEvents.Add(new TaskEventRow
        {
            WorkPackageId = workPackageId,
            RunId = wp.CurrentRunId ?? Guid.Empty,
            Sequence = sequence + 1,
            Type = type,
            Message = message,
            PayloadJson = $"{{\"sourceRevisionId\":\"{revisionId:D}\"}}",
        });
    }

    private static async Task<SourceRevisionSummary> SummaryAsync(ManualStudioDbContext db, SourceRevisionRow revision,
        SourceArtifactRow artifact, bool isNew, CancellationToken ct)
    {
        return new SourceRevisionSummary(artifact.Id, revision.Id, revision.RevisionNo, artifact.DisplayName,
            Enum.TryParse<SourceRole>(revision.SourceRole, out var role) ? role : SourceRole.Other,
            revision.BlobHash, revision.ByteLength, revision.MediaType, revision.ParserVersion,
            revision.PrivacyClass, isNew, revision.CreatedAtUtc);
    }

    private static CommandResult<SourceRevisionSummary> Fail(string message, string code = AutomationErrorCodes.SourceInvalid) =>
        CommandResult<SourceRevisionSummary>.Rejected(code, message);
}
