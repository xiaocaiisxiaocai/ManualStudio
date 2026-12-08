using ManualStudio.Assembly;
using System.Text.Json;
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
        if (module.Scope == ModuleScope.Machine && module.MachineId is null)
            throw new InvalidOperationException("機型範圍的模組必須指定機型。");
        if (module.Scope == ModuleScope.Series && module.SeriesId is null)
            throw new InvalidOperationException("系列範圍的模組必須指定系列。");
        module.Key = module.Key.Trim();
        module.SeriesId = module.Scope == ModuleScope.Series ? module.SeriesId : null;
        module.MachineId = module.Scope == ModuleScope.Machine ? module.MachineId : null;
        using var db = factory.Create();
        return new EfModuleStore(db).Add(module, author, "建立");
    }

    /// <summary>Saves edited content and metadata. Content changes create a new version.</summary>
    public Module Save(Module edited, string? author, string? note = null) =>
        SaveWithFields(edited, null, null, author, note);

    /// <summary>Saves edited library content and any inline-filled machine/company fields atomically in one transaction.</summary>
    public Module SaveWithFields(Module edited, int? machineId, IReadOnlyDictionary<string, string>? filledValues,
        string? author, string? note = null)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var module = SaveCore(db, edited, author, note);
        if (filledValues is { Count: > 0 })
            ManualFieldService.ApplyForMachineInContext(db, machineId, filledValues);
        db.SaveChanges();
        transaction.Commit();
        return module;
    }

    /// <summary>Applies a library edit in a caller-owned context; the caller controls saving and the transaction.</summary>
    internal static Module SaveCore(ManualStudioDbContext db, Module edited, string? author, string? note = null,
        int? excludeManualId = null)
    {
        var module = db.Modules.Find(edited.Id) ?? throw new InvalidOperationException("模組已被刪除。");
        var trimmedKey = edited.Key.Trim();
        if (trimmedKey.Length == 0)
            throw new InvalidOperationException("模組鍵值不能為空。");
        if (SixChapterDefaults.IsDefault(module) && edited.Scope != ModuleScope.Builtin)
            throw new InvalidOperationException("这是所有机型使用的默认章节，请保留为全部机型；需要专用内容时请新建一项。");
        if (SixChapterDefaults.IsDefault(module) && !string.Equals(trimmedKey, module.Key, StringComparison.Ordinal))
            throw new InvalidOperationException("这是六章手册的默认内容，不能修改其内部标识。");
        if (edited.Scope == ModuleScope.Machine && edited.MachineId is null)
            throw new InvalidOperationException("機型範圍的模組必須指定機型。");
        if (edited.Scope == ModuleScope.Series && edited.SeriesId is null)
            throw new InvalidOperationException("系列範圍的模組必須指定系列。");
        foreach (var machineId in DefaultMachineIds(db, edited.Id))
        {
            if (!db.Machines.Any(machine => machine.Id == machineId)) continue;
            var lineage = DataHelpers.LoadLineage(db, machineId);
            if (!ModuleResolver.IsVisible(edited, lineage))
                throw new InvalidOperationException($"此内容仍用于机型「{lineage.Machine.Code}」的新手册，请先在机型常用章节中取消选择，再修改适用范围。");
        }
        module.Key = trimmedKey;
        module.SortOrder = edited.SortOrder;
        module.Notes = edited.Notes;
        module.Scope = edited.Scope;
        module.SeriesId = edited.Scope == ModuleScope.Series ? edited.SeriesId : null;
        module.MachineId = edited.Scope == ModuleScope.Machine ? edited.MachineId : null;
        if (DataHelpers.ApplyContent(db, module, edited.Title, edited.Blocks, edited.Condition, author, note))
            ManualWriteGuard.InvalidateReferences(db, module.Id, excludeManualId);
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
        using var transaction = db.Database.BeginTransaction();
        var module = db.Modules.Find(moduleId) ?? throw new InvalidOperationException("模組已被刪除。");
        var revision = db.ModuleRevisions.AsNoTracking().FirstOrDefault(r => r.ModuleId == moduleId && r.Version == version)
            ?? throw new InvalidOperationException($"找不到版本 v{version}。");
        if (DataHelpers.ApplyContent(db, module, revision.Title, revision.Blocks, revision.Condition, author, $"回滾至 v{version}"))
            ManualWriteGuard.InvalidateReferences(db, module.Id);
        db.SaveChanges();
        transaction.Commit();
        return module;
    }

    public int UsageCount(int moduleId)
    {
        using var db = factory.Create();
        return db.ManualNodes.Count(n => n.ModuleId == moduleId);
    }

    /// <summary>Deletes a module that no manual, derived override, binding or skeleton uses. Returns an explanation when it cannot.</summary>
    public string? Delete(int moduleId)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var module = db.Modules.AsNoTracking().FirstOrDefault(item => item.Id == moduleId);
        if (module is null)
            return null;
        if (SixChapterDefaults.IsDefault(module))
            return "这是六章手册的默认内容，可以修改正文，不能直接删除。";
        if (HasBindingDependency(db, moduleId, out var bindingError))
            return bindingError;
        var usage = db.ManualNodes.Count(n => n.ModuleId == moduleId);
        if (usage > 0)
            return $"有 {usage} 處手冊正在使用此模組，請先從手冊中移除。";
        var derived = db.Modules.Count(m => m.BaseModuleId == moduleId);
        if (derived > 0)
            return $"還有 {derived} 個派生版本以此模組為來源，請先處理派生版本後再刪除。";
        // A Builtin provider for a template key cannot be deleted just because one specific machine has a Machine override.
        var hasReplacementProvider = module.Scope == ModuleScope.Builtin
            ? db.Modules.Any(m => m.Key == module.Key && m.Id != moduleId && m.Scope == ModuleScope.Builtin)
            : db.Modules.Any(m => m.Key == module.Key && m.Id != moduleId);
        if (!hasReplacementProvider)
        {
            var template = db.Templates.AsNoTracking().ToList()
                .FirstOrDefault(t => TemplateUsesKey(t.Nodes, module.Key));
            if (template is not null)
                return $"骨架「{template.Name}」仍引用此模組，請先從骨架中移除後再刪除。";
        }
        db.Modules.Where(m => m.Id == moduleId).ExecuteDelete();
        db.Settings.Where(s => s.Key == ManualChapterCatalogService.SettingPrefix + moduleId).ExecuteDelete();
        transaction.Commit();
        return null;
    }

    internal static bool TemplateUsesKey(IEnumerable<TemplateNode> nodes, string key) =>
        nodes.Any(n => string.Equals(n.ModuleKey, key, StringComparison.Ordinal) || TemplateUsesKey(n.Children, key));

    internal static bool IsReferencedByTemplate(ManualStudioDbContext db, Module module)
    {
        var hasReplacement = module.Scope == ModuleScope.Builtin
            ? db.Modules.Any(m => m.Key == module.Key && m.Id != module.Id && m.Scope == ModuleScope.Builtin)
            : db.Modules.Any(m => m.Key == module.Key && m.Id != module.Id);
        return !hasReplacement && db.Templates.AsNoTracking().ToList().Any(t => TemplateUsesKey(t.Nodes, module.Key));
    }

    internal static bool HasBindingDependency(ManualStudioDbContext db, int moduleId, out string? error)
    {
        const string prefix = "six-chapter.bindings.";
        foreach (var setting in db.Settings.AsNoTracking().Where(item => item.Key.StartsWith(prefix)).ToList())
        {
            try
            {
                using var json = JsonDocument.Parse(setting.Value);
                if (json.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = $"无法核对机型常用章节配置「{setting.Key}」，为保护数据安全已停止删除。";
                    return true;
                }
                foreach (var property in new[] { "ActionModuleIds", "FaultModuleIds" })
                {
                    if (!json.RootElement.TryGetProperty(property, out var list))
                        continue;
                    if (list.ValueKind != JsonValueKind.Array)
                    {
                        error = $"无法核对机型常用章节配置「{setting.Key}」，为保护数据安全已停止删除。";
                        return true;
                    }
                    foreach (var value in list.EnumerateArray())
                    {
                        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var found))
                        {
                            error = $"无法核对机型常用章节配置「{setting.Key}」，为保护数据安全已停止删除。";
                            return true;
                        }
                        if (found == moduleId)
                        {
                            error = "此内容仍被机型常用章节选用，请先取消选择后再删除。";
                            return true;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                error = $"无法读取机型常用章节配置「{setting.Key}」，为保护数据安全已停止删除。";
                return true;
            }
        }
        error = null;
        return false;
    }

    private static HashSet<int> DefaultMachineIds(ManualStudioDbContext db, int moduleId)
    {
        const string prefix = "six-chapter.bindings.";
        var machines = new HashSet<int>();
        foreach (var setting in db.Settings.AsNoTracking().Where(item => item.Key.StartsWith(prefix)).ToList())
        {
            if (!int.TryParse(setting.Key[prefix.Length..], out var id)) continue;
            try
            {
                using var json = JsonDocument.Parse(setting.Value);
                if (json.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException($"无法核对机型常用章节配置「{setting.Key}」，请先修复配置后再修改适用范围。");
                foreach (var property in new[] { "ActionModuleIds", "FaultModuleIds" })
                {
                    if (!json.RootElement.TryGetProperty(property, out var list))
                        continue;
                    if (list.ValueKind != JsonValueKind.Array)
                        throw new InvalidOperationException($"无法核对机型常用章节配置「{setting.Key}」，请先修复配置后再修改适用范围。");
                    foreach (var value in list.EnumerateArray())
                    {
                        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var found))
                            throw new InvalidOperationException($"无法核对机型常用章节配置「{setting.Key}」，请先修复配置后再修改适用范围。");
                        if (found == moduleId)
                            machines.Add(id);
                    }
                }
            }
            catch (JsonException)
            {
                throw new InvalidOperationException($"无法读取机型常用章节配置「{setting.Key}」，请先修复配置后再修改适用范围。");
            }
        }
        return machines;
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
