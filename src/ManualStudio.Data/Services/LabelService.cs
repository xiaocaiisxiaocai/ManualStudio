using System.Text.Json;
using ManualStudio.Automation.Contracts.Knowledge;
using ManualStudio.Automation.Contracts.Ports;
using ManualStudio.Core.Model;
using ManualStudio.Data.Knowledge;
using ManualStudio.Language;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

/// <summary>What the library already holds for a label, checked before collecting it.</summary>
public sealed record LabelLookup(LabelEntry? Exact, IReadOnlyList<LabelEntry> Similar);

/// <summary>
/// The label library (释义库) and sentence templates.
/// Once a knowledge release is published it is the single authority: the matcher is built from the release's generic
/// entries instead of the compatibility table, so a flattened row can never disagree with the versioned knowledge.
/// Context-specific variants are not flattened here; they must be resolved through the knowledge catalog.
/// </summary>
public sealed class LabelService(DataContextFactory factory)
{
    public IReadOnlyList<LabelEntry> List(string? search = null)
    {
        using var db = factory.Create();
        var entries = db.LabelEntries.AsNoTracking().ToList();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            entries = entries.Where(e =>
                e.Label.Contains(term, StringComparison.OrdinalIgnoreCase)
                || e.Description.Contains(term, StringComparison.OrdinalIgnoreCase)
                || e.Aliases.Any(a => a.Contains(term, StringComparison.OrdinalIgnoreCase))).ToList();
        }
        return entries.OrderBy(e => e.Scope).ThenBy(e => e.Label, StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<LabelPattern> Patterns()
    {
        using var db = factory.Create();
        return db.LabelPatterns.AsNoTracking().OrderBy(p => p.Priority).ThenBy(p => p.Id).ToList();
    }

    public LabelMatcher Matcher()
    {
        using var db = factory.Create();
        var releaseId = db.KnowledgeChannels.AsNoTracking().Where(c => c.Name == "default")
            .Select(c => c.ActiveReleaseId).FirstOrDefault();
        // Once a release is published it is the only authority. The compatibility table is not consulted at all then: it
        // stores one row per label and scope, so it can only represent one applicability and would hand a
        // machine-specific explanation to every machine as if it were generic.
        return releaseId is Guid active
            ? ReleaseMatcher(db, active)
            : new LabelMatcher(db.LabelEntries.AsNoTracking().ToList(), db.LabelPatterns.AsNoTracking().ToList());
    }

    public LabelLookup Lookup(string label, MachineLineage? lineage)
    {
        var matcher = Matcher();
        return new LabelLookup(matcher.FindExact(label, lineage), matcher.FindSimilar(label, lineage));
    }

    /// <summary>
    /// Looks up many labels with one matcher. Collecting a screen's labels one by one rebuilt the whole library and the
    /// active release for every element; this keeps the same matcher for the whole batch.
    /// </summary>
    public IReadOnlyDictionary<string, LabelLookup> LookupMany(IEnumerable<string> labels, MachineLineage? lineage)
    {
        var matcher = Matcher();
        return labels.Distinct(StringComparer.Ordinal).ToDictionary(
            label => label,
            label => new LabelLookup(matcher.FindExact(label, lineage), matcher.FindSimilar(label, lineage)),
            StringComparer.Ordinal);
    }

    private static LabelMatcher ReleaseMatcher(ManualStudioDbContext db, Guid active)
    {
        var rows = (from link in db.KnowledgeReleaseEntries.AsNoTracking()
                    join revision in db.KnowledgeEntryRevisions.AsNoTracking() on link.EntryRevisionId equals revision.Id
                    join entry in db.KnowledgeEntries.AsNoTracking() on revision.EntryId equals entry.Id
                    where link.ReleaseId == active
                    select new { revision, entry.Kind }).ToList();
        // Compatibility ids keep the "update this entry" and "add alias to this entry" flows working on real rows.
        var legacy = db.LabelEntries.AsNoTracking().ToList();
        var entries = new List<LabelEntry>();
        var patterns = new List<LabelPattern>();
        foreach (var row in rows)
        {
            if (!string.IsNullOrWhiteSpace(row.revision.ContextRuleJson)) continue;
            if (row.Kind == nameof(KnowledgeEntryKind.Pattern))
            {
                patterns.Add(ToPattern(row.revision));
                continue;
            }
            if (ToEntry(row.revision, legacy) is { } entry) entries.Add(entry);
        }
        // An empty result stays empty: falling back to the compatibility table would resurrect unscoped explanations.
        return new LabelMatcher(entries, patterns);
    }

    private static LabelEntry? ToEntry(KnowledgeEntryRevisionRow revision, IReadOnlyList<LabelEntry> legacy)
    {
        var scopeInfo = ScopeOf(revision.ScopeOwnerKey);
        if (scopeInfo is null) return null;
        var (scope, seriesId, machineId) = scopeInfo.Value;
        var existing = legacy.FirstOrDefault(l => l.Label == revision.RawLabel && l.Scope == scope
            && l.SeriesId == seriesId && l.MachineId == machineId);
        return new LabelEntry
        {
            Id = existing?.Id ?? 0,
            Label = revision.RawLabel,
            Description = revision.Description,
            Aliases = JsonSerializer.Deserialize<List<string>>(revision.AliasesJson) ?? [],
            Kind = Enum.TryParse<ElementKind>(revision.ElementKind, out var kind) ? kind : ElementKind.Button,
            Scope = scope,
            SeriesId = seriesId,
            MachineId = machineId,
            Notes = existing?.Notes ?? "知识版本",
            UpdatedAt = revision.CreatedAtUtc,
            UpdatedBy = "knowledge-release",
        };
    }

    private static LabelPattern ToPattern(KnowledgeEntryRevisionRow revision)
    {
        var parameters = string.IsNullOrWhiteSpace(revision.ParametersJson)
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(revision.ParametersJson);
        var template = parameters is not null && parameters.TryGetValue("template", out var t) ? t.GetString() : null;
        var priority = parameters is not null && parameters.TryGetValue("priority", out var p) && p.TryGetInt32(out var n) ? n : 0;
        var regex = parameters is not null && parameters.TryGetValue("regex", out var r) ? r.GetString() : null;
        return new LabelPattern
        {
            Regex = regex ?? revision.RawLabel,
            Template = template ?? revision.Description,
            Kind = Enum.TryParse<ElementKind>(revision.ElementKind, out var kind) ? kind : ElementKind.Button,
            Priority = priority,
            Notes = "知识版本",
        };
    }

    private static (ModuleScope Scope, int? SeriesId, int? MachineId)? ScopeOf(string scopeOwnerKey)
    {
        if (scopeOwnerKey == KnowledgeScopeKey.Builtin) return (ModuleScope.Builtin, null, null);
        if (scopeOwnerKey.StartsWith("series:", StringComparison.Ordinal)
            && int.TryParse(scopeOwnerKey.AsSpan(7), out var series)) return (ModuleScope.Series, series, null);
        if (scopeOwnerKey.StartsWith("machine:", StringComparison.Ordinal)
            && int.TryParse(scopeOwnerKey.AsSpan(8), out var machine)) return (ModuleScope.Machine, null, machine);
        return null;
    }

    /// <summary>
    /// True when the compatibility row is a projection of a published knowledge release. Those rows must be edited
    /// through the knowledge catalog; writing them here would either be overwritten by the next release or silently
    /// diverge from the versioned authority.
    /// </summary>
    public static bool IsProjected(LabelEntry entry) =>
        entry.Notes?.StartsWith(KnowledgeReleaseService.ProjectionNotePrefix, StringComparison.Ordinal) == true;

    /// <summary>Adds or updates an entry; a changed description keeps the previous one in the history.</summary>
    public LabelEntry Save(LabelEntry edited, string? author)
    {
        if (string.IsNullOrWhiteSpace(edited.Label))
            throw new InvalidOperationException("画面文字不能为空。");
        using var db = factory.Create();
        var entry = edited.Id == 0 ? new LabelEntry() : db.LabelEntries.Find(edited.Id)
            ?? throw new InvalidOperationException("释义条目已被删除。");
        if (entry.Id != 0 && IsProjected(entry))
            throw new InvalidOperationException(
                "该释义条目来自历史已发布知识版本，目前只读；需要调整本手册的说明时，请在模块库或手册工作台中编辑对应元件。");
        if (entry.Id != 0 && entry.Description != edited.Description && entry.Description.Length > 0)
            entry.History = [.. entry.History, new LabelHistory(entry.UpdatedAt, entry.UpdatedBy, entry.Description)];
        entry.Label = edited.Label.Trim();
        entry.Aliases = edited.Aliases.Select(a => a.Trim()).Where(a => a.Length > 0 && a != entry.Label).Distinct().ToList();
        entry.Kind = edited.Kind;
        entry.Description = edited.Description.Trim();
        entry.LabelEn = string.IsNullOrWhiteSpace(edited.LabelEn) ? null : edited.LabelEn.Trim();
        entry.Scope = edited.Scope;
        entry.SeriesId = edited.Scope == ModuleScope.Series ? edited.SeriesId : null;
        entry.MachineId = edited.Scope == ModuleScope.Machine ? edited.MachineId : null;
        entry.Notes = edited.Notes;
        entry.UpdatedAt = DateTime.Now;
        entry.UpdatedBy = author;
        if (entry.Id == 0)
            db.LabelEntries.Add(entry);
        db.SaveChanges();
        return entry;
    }

    public void AddAlias(int entryId, string alias, string? author)
    {
        using var db = factory.Create();
        var entry = db.LabelEntries.Find(entryId) ?? throw new InvalidOperationException("释义条目已被删除。");
        if (!LabelMatcher.Matches(entry, TextMatching.Normalize(alias)))
        {
            entry.Aliases = [.. entry.Aliases, alias.Trim()];
            entry.UpdatedAt = DateTime.Now;
            entry.UpdatedBy = author;
            db.SaveChanges();
        }
    }

    public void Delete(int entryId)
    {
        using var db = factory.Create();
        db.LabelEntries.Where(e => e.Id == entryId).ExecuteDelete();
    }

    /// <summary>Replaces all sentence templates.</summary>
    public void SavePatterns(IEnumerable<LabelPattern> patterns)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        db.LabelPatterns.ExecuteDelete();
        foreach (var pattern in patterns.Where(p => !string.IsNullOrWhiteSpace(p.Regex)))
            db.LabelPatterns.Add(new LabelPattern
            {
                Regex = pattern.Regex.Trim(),
                Kind = pattern.Kind,
                Template = pattern.Template.Trim(),
                Priority = pattern.Priority,
                Notes = pattern.Notes,
            });
        db.SaveChanges();
        transaction.Commit();
    }
}
