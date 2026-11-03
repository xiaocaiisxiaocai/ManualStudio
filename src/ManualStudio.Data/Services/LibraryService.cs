using ManualStudio.Assembly;
using ManualStudio.Core.Model;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

public sealed record ModuleQuery(string? Search = null, ModuleType? Type = null, ModuleScope? Scope = null);

/// <summary>Library maintenance: browsing, versioned saves, history and rollback.</summary>
public sealed class LibraryService(DataContextFactory factory)
{
    public IReadOnlyList<Module> List(ModuleQuery query)
    {
        using var db = factory.Create();
        var modules = db.Modules.AsNoTracking().AsQueryable();
        if (query.Type is { } type)
            modules = modules.Where(m => m.Type == type);
        if (query.Scope is { } scope)
            modules = modules.Where(m => m.Scope == scope);
        return Filter(modules.ToList(), query.Search);
    }

    /// <summary>Modules a machine can use: builtin, its series, and its own or inherited machine modules.</summary>
    public IReadOnlyList<Module> ListVisible(MachineLineage lineage, string? search = null, ModuleType? type = null)
    {
        using var db = factory.Create();
        var modules = db.Modules.AsNoTracking().AsQueryable();
        if (type is { } t)
            modules = modules.Where(m => m.Type == t);
        return Filter(modules.ToList().Where(m => ModuleResolver.IsVisible(m, lineage)), search);
    }

    private static List<Module> Filter(IEnumerable<Module> modules, string? search)
    {
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            modules = modules.Where(m =>
                m.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                || m.Key.Contains(term, StringComparison.OrdinalIgnoreCase)
                || m.Blocks.SelectMany(b => b.Texts()).Any(t => t.Contains(term, StringComparison.OrdinalIgnoreCase)));
        }
        return modules.OrderBy(m => m.Scope).ThenBy(m => m.Type).ThenBy(m => m.SortOrder).ThenBy(m => m.Title).ToList();
    }

    public Module? Get(int id)
    {
        using var db = factory.Create();
        return db.Modules.AsNoTracking().FirstOrDefault(m => m.Id == id);
    }

    public Dictionary<int, Module> GetMany(IEnumerable<int> ids)
    {
        var set = ids.Distinct().ToList();
        using var db = factory.Create();
        return db.Modules.AsNoTracking().Where(m => set.Contains(m.Id)).ToDictionary(m => m.Id);
    }

    public Module Create(Module module, string? author)
    {
        using var db = factory.Create();
        return new EfModuleStore(db).Add(module, author, "建立");
    }

    /// <summary>Saves edited content and metadata. Content changes create a new version.</summary>
    public Module Save(Module edited, string? author, string? note = null)
    {
        using var db = factory.Create();
        var module = db.Modules.Find(edited.Id) ?? throw new InvalidOperationException("模組已被刪除。");
        if (edited.Scope == ModuleScope.Machine && edited.MachineId is null)
            throw new InvalidOperationException("機型範圍的模組必須指定機型。");
        if (edited.Scope == ModuleScope.Series && edited.SeriesId is null)
            throw new InvalidOperationException("系列範圍的模組必須指定系列。");
        module.Key = edited.Key.Trim();
        module.SortOrder = edited.SortOrder;
        module.Notes = edited.Notes;
        module.Scope = edited.Scope;
        module.SeriesId = edited.Scope == ModuleScope.Series ? edited.SeriesId : null;
        module.MachineId = edited.Scope == ModuleScope.Machine ? edited.MachineId : null;
        DataHelpers.ApplyContent(db, module, edited.Title, edited.Blocks, edited.Condition, author, note);
        db.SaveChanges();
        return module;
    }

    public IReadOnlyList<ModuleRevision> Revisions(int moduleId)
    {
        using var db = factory.Create();
        return db.ModuleRevisions.AsNoTracking()
            .Where(r => r.ModuleId == moduleId)
            .OrderByDescending(r => r.Version)
            .ToList();
    }

    /// <summary>Restores an old version's content as a new version (history is never rewritten).</summary>
    public Module Rollback(int moduleId, int version, string? author)
    {
        using var db = factory.Create();
        var module = db.Modules.Find(moduleId) ?? throw new InvalidOperationException("模組已被刪除。");
        var revision = db.ModuleRevisions.AsNoTracking().FirstOrDefault(r => r.ModuleId == moduleId && r.Version == version)
            ?? throw new InvalidOperationException($"找不到版本 v{version}。");
        DataHelpers.ApplyContent(db, module, revision.Title, revision.Blocks, revision.Condition, author, $"回滾至 v{version}");
        db.SaveChanges();
        return module;
    }

    public int UsageCount(int moduleId)
    {
        using var db = factory.Create();
        return db.ManualNodes.Count(n => n.ModuleId == moduleId);
    }

    /// <summary>Deletes a module that no manual uses. Returns an explanation when it cannot.</summary>
    public string? Delete(int moduleId)
    {
        using var db = factory.Create();
        var usage = db.ManualNodes.Count(n => n.ModuleId == moduleId);
        if (usage > 0)
            return $"有 {usage} 處手冊正在使用此模組，請先從手冊中移除。";
        db.Modules.Where(m => m.Id == moduleId).ExecuteDelete();
        return null;
    }

    /// <summary>Every feature name used by machines or conditions, for condition editing hints.</summary>
    public IReadOnlyList<string> KnownFeatures()
    {
        using var db = factory.Create();
        var fromMachines = db.Machines.AsNoTracking().ToList().SelectMany(m => m.Features);
        var fromModules = db.Modules.AsNoTracking().ToList()
            .Select(m => m.Condition)
            .Where(c => c is not null)
            .SelectMany(c => c!.AllOf.Concat(c.AnyOf).Concat(c.NoneOf));
        return fromMachines.Concat(fromModules).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList();
    }
}
