using System.Data.Common;
using System.Text.Json;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Automation.Contracts.Jobs;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Automation.Contracts.Sources;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Automation;

/// <summary>
/// Append-only evidence storage and a scope-limited retriever. An empty result means no match; a fault returns
/// Unavailable with a reason so callers never report "no match" on infrastructure failure.
/// </summary>
public sealed class EvidenceStore(DataContextFactory factory) : IEvidenceStore, IEvidenceRetriever
{
    public const string RetrieverVersion = "evidence-keyword-v1";

    public async Task<CommandResult<string>> AppendAnalysisAsync(Guid sourceRevisionId, string analysisVersion,
        IReadOnlyList<EvidenceItem> items, CancellationToken ct = default)
    {
        if (items.Count == 0)
            return CommandResult<string>.Rejected(AutomationErrorCodes.SourceInvalid, "没有可追加的证据。");
        if (items.Any(i => i.SourceRevisionId != sourceRevisionId))
            return CommandResult<string>.Rejected(AutomationErrorCodes.EvidenceHashMismatch, "证据的 source revision 不一致。");

        await using var db = factory.Create();
        if (!await db.SourceRevisions.AnyAsync(r => r.Id == sourceRevisionId, ct))
            return CommandResult<string>.Rejected(AutomationErrorCodes.NotFound, "找不到来源修订。");

        var existing = await db.EvidenceItems.AsNoTracking()
            .Where(e => e.SourceRevisionId == sourceRevisionId && e.AnalysisVersion == analysisVersion)
            .ToListAsync(ct);
        if (existing.Count > 0)
            return CommandResult<string>.Already(ManifestHash(sourceRevisionId, analysisVersion, existing));

        foreach (var item in items)
        {
            db.EvidenceItems.Add(new EvidenceItemRow
            {
                Id = item.Id,
                SourceRevisionId = sourceRevisionId,
                AnalysisVersion = analysisVersion,
                LocatorJson = item.Locator is null ? null : JsonSerializer.Serialize(item.Locator),
                RawTextHash = item.RawTextHash,
                Excerpt = item.Excerpt,
                ImageOccurrenceId = item.ImageOccurrenceId,
                OcrBox = item.OcrBox,
                ExtractionMethod = item.ExtractionMethod,
                ExtractionVersion = item.ExtractionVersion,
                FactKind = item.FactKind.ToString(),
                ValueJson = item.ValueJson,
                Unit = item.Unit,
                SemanticRole = item.SemanticRole.ToString(),
                VerificationState = item.Verification.ToString(),
                CreatedAtUtc = item.CreatedAtUtc == default ? DateTime.UtcNow : item.CreatedAtUtc,
            });
        }
        try
        {
            await db.SaveChangesAsync(ct);
            return CommandResult<string>.Ok(ManifestHash(sourceRevisionId, analysisVersion, items.Select(ToRow).ToList()));
        }
        catch (DbUpdateException ex)
        {
            return CommandResult<string>.Conflict(AutomationErrorCodes.EvidenceHashMismatch, "证据追加失败：" + ex.Message);
        }
    }

    public async Task<CommandResult<EvidencePacket>> QueryAsync(EvidenceQuery query, RunScope scope,
        CancellationToken ct = default)
    {
        if (query.AllowedSourceRevisionIds.Count == 0)
            return CommandResult<EvidencePacket>.Ok(new EvidencePacket([], CanonicalJson.Hash(new { query }),
                [], [], [], RetrieverVersion, Notes: ["任务没有允许的来源。"]));
        try
        {
            await using var db = factory.Create();
            var allowed = query.AllowedSourceRevisionIds.ToList();
            var baseQuery = from e in db.EvidenceItems.AsNoTracking()
                            join rev in db.SourceRevisions.AsNoTracking() on e.SourceRevisionId equals rev.Id
                            where e.SourceRevisionId != null && allowed.Contains(e.SourceRevisionId.Value)
                            select new { e, rev.PrivacyClass };

            if (query.ExcludeRestricted)
                baseQuery = baseQuery.Where(x => x.PrivacyClass != "Restricted" && x.PrivacyClass != "SecretNeverSend");
            if (query.FactKinds.Count > 0)
            {
                var kinds = query.FactKinds.Select(k => k.ToString()).ToList();
                baseQuery = baseQuery.Where(x => kinds.Contains(x.e.FactKind));
            }
            if (query.Keywords.Count > 0)
            {
                var first = query.Keywords[0];
                baseQuery = baseQuery.Where(x => x.e.Excerpt != null && x.e.Excerpt.Contains(first));
            }

            var total = await baseQuery.CountAsync(ct);
            var rows = await baseQuery.OrderBy(x => x.e.CreatedAtUtc).Take(Math.Max(1, query.MaxItems)).ToListAsync(ct);
            var coverage = await db.EvidenceItems.AsNoTracking()
                .Where(e => e.SourceRevisionId != null && allowed.Contains(e.SourceRevisionId.Value))
                .Select(e => e.FactKind).Distinct().ToListAsync(ct);
            var omitted = new List<EvidenceOmission>();
            if (total > rows.Count)
                omitted.Add(new EvidenceOmission(null, $"结果 {total} 条，预算 {query.MaxItems} 条；另有 {total - rows.Count} 条未返回。"));
            if (query.Keywords.Count > 1)
                omitted.Add(new EvidenceOmission(null, "关键词过滤当前只应用第一个关键词；其余关键词未参与检索。"));

            var items = rows.Select(x => ToDto(x.e,
                Enum.TryParse<SourcePrivacyClass>(x.PrivacyClass, out var privacy) ? privacy : SourcePrivacyClass.Normal)).ToList();
            var conflicts = items.Where(i => i.Verification == VerificationState.Conflicting).Select(i => i.Id.ToString("D")).ToList();
            var notes = new List<string>();
            if (query.SemanticQuery is not null)
                notes.Add("语义检索未启用（可选 embedding 关闭）；本次仅使用关键词/事实过滤，不能视为语义无匹配。");
            var packet = new EvidencePacket(items,
                CanonicalJson.Hash(new { query, Ids = items.Select(i => i.Id), RetrieverVersion }),
                coverage.Select(k => Enum.Parse<FactKind>(k)).ToList(), omitted, conflicts, RetrieverVersion, Notes: notes);
            return CommandResult<EvidencePacket>.Ok(packet);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            return CommandResult<EvidencePacket>.Ok(new EvidencePacket([], "", [], [], [], RetrieverVersion,
                Unavailable: true, UnavailableReason: "证据检索不可用：" + ex.Message));
        }
    }

    private static EvidenceItemRow ToRow(EvidenceItem item) => new()
    {
        Id = item.Id, SourceRevisionId = item.SourceRevisionId, LocatorJson = item.Locator is null ? null : JsonSerializer.Serialize(item.Locator),
        RawTextHash = item.RawTextHash, Excerpt = item.Excerpt, ImageOccurrenceId = item.ImageOccurrenceId,
        OcrBox = item.OcrBox, ExtractionMethod = item.ExtractionMethod, ExtractionVersion = item.ExtractionVersion,
        FactKind = item.FactKind.ToString(), ValueJson = item.ValueJson, Unit = item.Unit,
        SemanticRole = item.SemanticRole.ToString(), VerificationState = item.Verification.ToString(), CreatedAtUtc = item.CreatedAtUtc,
    };

    private static EvidenceItem ToDto(EvidenceItemRow row, SourcePrivacyClass privacy)
    {
        SourceLocator? locator = null;
        if (row.LocatorJson is not null)
        {
            try { locator = JsonSerializer.Deserialize<SourceLocator>(row.LocatorJson); }
            catch (JsonException) { }
        }
        return new EvidenceItem(row.Id, row.SourceRevisionId, locator, row.RawTextHash, row.Excerpt,
            row.ImageOccurrenceId, row.OcrBox, row.ExtractionMethod, row.ExtractionVersion,
            Enum.TryParse<FactKind>(row.FactKind, out var kind) ? kind : FactKind.Other,
            row.ValueJson, row.Unit,
            Enum.TryParse<SemanticRole>(row.SemanticRole, out var role) ? role : SemanticRole.Unknown,
            Enum.TryParse<VerificationState>(row.VerificationState, out var state) ? state : VerificationState.Unverified,
            row.CreatedAtUtc, privacy);
    }

    private static string ManifestHash(Guid revisionId, string analysisVersion, IEnumerable<EvidenceItemRow> items) =>
        CanonicalJson.Hash(new
        {
            revisionId, analysisVersion,
            Items = items.OrderBy(i => i.Id).Select(i => new { i.Id, i.RawTextHash, i.LocatorJson, i.Excerpt }).ToList(),
        });
}
