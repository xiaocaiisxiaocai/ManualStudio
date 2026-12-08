using ManualStudio.Core.Model;
using ManualStudio.Language;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

/// <summary>What the library already holds for a label, checked before collecting it.</summary>
public sealed record LabelLookup(LabelEntry? Exact, IReadOnlyList<LabelEntry> Similar);

/// <summary>
/// The label library (释义库) and sentence templates.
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
        return new LabelMatcher(db.LabelEntries.AsNoTracking().ToList(), db.LabelPatterns.AsNoTracking().ToList());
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

    /// <summary>Adds or updates an entry; a changed description keeps the previous one in the history.</summary>
    public LabelEntry Save(LabelEntry edited, string? author)
    {
        if (string.IsNullOrWhiteSpace(edited.Label))
            throw new InvalidOperationException("画面文字不能为空。");
        if (edited.Scope == ModuleScope.Machine && edited.MachineId is null)
            throw new InvalidOperationException("机型范围的释义条目必须指定机型。");
        if (edited.Scope == ModuleScope.Series && edited.SeriesId is null)
            throw new InvalidOperationException("系列范围的释义条目必须指定系列。");
        using var db = factory.Create();
        if (edited.Scope == ModuleScope.Machine && !db.Machines.Any(m => m.Id == edited.MachineId))
            throw new InvalidOperationException("所选机型已不存在，请重新选择后再保存。");
        if (edited.Scope == ModuleScope.Series && !db.Series.Any(s => s.Id == edited.SeriesId))
            throw new InvalidOperationException("所选产品系列已不存在，请重新选择后再保存。");
        var entry = edited.Id == 0 ? new LabelEntry() : db.LabelEntries.Find(edited.Id)
            ?? throw new InvalidOperationException("释义条目已被删除。");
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
        var trimmed = alias.Trim();
        if (trimmed.Length == 0)
            return;
        using var db = factory.Create();
        var entry = db.LabelEntries.Find(entryId) ?? throw new InvalidOperationException("释义条目已被删除。");
        if (!LabelMatcher.Matches(entry, TextMatching.Normalize(trimmed)))
        {
            entry.Aliases = [.. entry.Aliases, trimmed];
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
