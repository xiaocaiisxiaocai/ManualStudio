using System.Text.Json;
using ManualStudio.Core.Model;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

/// <summary>The business chapter a reusable module belongs to. Zero is deliberately not treated as chapter 2 or 4.</summary>
public enum ManualChapter
{
    Unclassified = 0,
    Safety = 1,
    Action = 2,
    Hmi = 3,
    Fault = 4,
    Maintenance = 5,
    Parts = 6,
}

/// <summary>A module and the effective chapter shown on the maintenance page.</summary>
public sealed record ManualChapterCatalogEntry(Module Module, ManualChapter Chapter, bool IsExplicit, bool IsReusable = true);

/// <summary>
/// Classifies every library module without changing the database schema. Explicit decisions are stored by module id;
/// otherwise a derived module inherits its base module's decision before conservative key/type defaults are applied.
/// </summary>
public sealed class ManualChapterCatalogService(DataContextFactory factory)
{
    internal const string SettingPrefix = "module.chapter.";
    private const string BindingPrefix = "six-chapter.bindings.";

    public ManualChapter GetChapter(Module module)
    {
        ArgumentNullException.ThrowIfNull(module);
        using var db = factory.Create();
        var modules = db.Modules.AsNoTracking().ToDictionary(m => m.Id);
        if (module.Id == 0 || !modules.ContainsKey(module.Id))
            modules[module.Id] = module;
        return Resolve(module, modules, ReadExplicit(db), []);
    }

    /// <summary>
    /// Stores an explicit decision, including Unclassified, so defaults cannot silently move the module later.
    /// A chapter 2/4 binding must be removed before its module can be moved to a different chapter.
    /// </summary>
    public void SetChapter(int moduleId, ManualChapter chapter)
    {
        ValidateChapter(chapter);
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        SetChapter(db, moduleId, chapter);
        db.SaveChanges();
        transaction.Commit();
    }

    /// <summary>All modules, including unclassified ones, for the module-maintenance page.</summary>
    public IReadOnlyList<ManualChapterCatalogEntry> List()
    {
        using var db = factory.Create();
        var modules = db.Modules.AsNoTracking().OrderBy(m => m.SortOrder).ThenBy(m => m.Title).ThenBy(m => m.Id).ToList();
        var explicitChapters = ReadExplicit(db);
        var boundIds = ReadBoundIds(db);
        var byId = modules.ToDictionary(m => m.Id);
        return modules.Select(module => new ManualChapterCatalogEntry(
            module,
            Resolve(module, byId, explicitChapters, []),
            explicitChapters.ContainsKey(module.Id),
            !IsPerManual(module) || boundIds.Contains(module.Id))).ToList();
    }

    internal static IReadOnlyDictionary<int, ManualChapter> ResolveAll(ManualStudioDbContext db)
    {
        var modules = db.Modules.AsNoTracking().ToList();
        return ResolveAll(modules, ReadExplicit(db));
    }

    internal static IReadOnlyDictionary<int, ManualChapter> ResolveAll(ManualStudioDbContext db,
        IReadOnlyDictionary<int, ManualChapter> explicitChapters)
    {
        var modules = db.Modules.AsNoTracking().ToList();
        return ResolveAll(modules, explicitChapters);
    }

    internal static void SetChapter(ManualStudioDbContext db, int moduleId, ManualChapter chapter)
    {
        ValidateChapter(chapter);
        var modules = db.Modules.AsNoTracking().ToList();
        var module = modules.FirstOrDefault(m => m.Id == moduleId)
            ?? throw new InvalidOperationException($"找不到模块（Id={moduleId}）。");
        var explicitChapters = ReadExplicit(db);
        var before = ResolveAll(modules, explicitChapters);
        var proposed = new Dictionary<int, ManualChapter>(explicitChapters) { [moduleId] = chapter };
        var after = ResolveAll(modules, proposed);
        var affected = after.Where(pair => before.GetValueOrDefault(pair.Key) != pair.Value)
            .Select(pair => pair.Key).ToHashSet();
        EnsureBindingsAllow(db, module, modules.ToDictionary(m => m.Id), after, affected);
        var key = SettingPrefix + moduleId;
        var value = ((int)chapter).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (db.Settings.Find(key) is { } setting)
            setting.Value = value;
        else
            db.Settings.Add(new AppSetting { Key = key, Value = value });
    }

    private static Dictionary<int, ManualChapter> ReadExplicit(ManualStudioDbContext db)
    {
        var result = new Dictionary<int, ManualChapter>();
        foreach (var setting in db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(SettingPrefix)).ToList())
        {
            if (!int.TryParse(setting.Key[SettingPrefix.Length..], out var moduleId)
                || !int.TryParse(setting.Value, out var value)
                || !Enum.IsDefined(typeof(ManualChapter), value))
                throw new InvalidDataException($"模块章节分类设置「{setting.Key}」无法读取。");
            result[moduleId] = (ManualChapter)value;
        }
        foreach (var entry in db.ChangeTracker.Entries<AppSetting>()
                     .Where(entry => entry.State != EntityState.Deleted && entry.Entity.Key.StartsWith(SettingPrefix)))
        {
            var setting = entry.Entity;
            if (!int.TryParse(setting.Key[SettingPrefix.Length..], out var moduleId)
                || !int.TryParse(setting.Value, out var value)
                || !Enum.IsDefined(typeof(ManualChapter), value))
                throw new InvalidDataException($"模块章节分类设置「{setting.Key}」无法读取。");
            result[moduleId] = (ManualChapter)value;
        }
        return result;
    }

    private static Dictionary<int, ManualChapter> ResolveAll(IReadOnlyList<Module> modules,
        IReadOnlyDictionary<int, ManualChapter> explicitChapters)
    {
        var byId = modules.ToDictionary(m => m.Id);
        return modules.ToDictionary(module => module.Id, module => Resolve(module, byId, explicitChapters, []));
    }

    private static ManualChapter Resolve(Module module, IReadOnlyDictionary<int, Module> modules,
        IReadOnlyDictionary<int, ManualChapter> explicitChapters, HashSet<int> path)
    {
        var resolution = ResolveCore(module, modules, explicitChapters, path);
        return resolution.Valid ? resolution.Chapter : Infer(module);
    }

    private static (ManualChapter Chapter, bool Valid) ResolveCore(Module module, IReadOnlyDictionary<int, Module> modules,
        IReadOnlyDictionary<int, ManualChapter> explicitChapters, HashSet<int> path)
    {
        if (explicitChapters.TryGetValue(module.Id, out var explicitChapter))
            return (explicitChapter, true);

        if (!path.Add(module.Id))
            return (ManualChapter.Unclassified, false);
        if (module.BaseModuleId is int baseId && modules.TryGetValue(baseId, out var baseModule))
        {
            var inherited = ResolveCore(baseModule, modules, explicitChapters, path);
            path.Remove(module.Id);
            return inherited;
        }
        path.Remove(module.Id);
        return (Infer(module), true);
    }

    private static ManualChapter Infer(Module module)
    {
        var key = module.Key.Trim();
        if (HasPrefix(key, "front.about")) return ManualChapter.Unclassified;
        if (HasAnyPrefix(key, "safety", "spec", "terms")) return ManualChapter.Safety;
        if (HasAnyPrefix(key, "motion", "action", "operation")) return ManualChapter.Action;
        if (HasAnyPrefix(key, "hmi", "screen")) return ManualChapter.Hmi;
        if (HasAnyPrefix(key, "fault", "alarm")) return ManualChapter.Fault;
        if (HasPrefix(key, "maintenance")) return ManualChapter.Maintenance;
        if (HasAnyPrefix(key, "bom", "parts")) return ManualChapter.Parts;

        return module.Type switch
        {
            ModuleType.Spec => ManualChapter.Safety,
            ModuleType.Screen => ManualChapter.Hmi,
            ModuleType.FaultTable or ModuleType.SignalLight => ManualChapter.Fault,
            ModuleType.Maintenance => ManualChapter.Maintenance,
            ModuleType.Bom => ManualChapter.Parts,
            _ => ManualChapter.Unclassified,
        };
    }

    private static void EnsureBindingsAllow(ManualStudioDbContext db, Module changed,
        IReadOnlyDictionary<int, Module> modules, IReadOnlyDictionary<int, ManualChapter> chapters,
        IReadOnlySet<int> affected)
    {
        if (affected.Count == 0)
            return;
        foreach (var setting in db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(BindingPrefix)).ToList())
        {
            try
            {
                using var document = JsonDocument.Parse(setting.Value);
                var root = document.RootElement;
                foreach (var id in Ids(root, "ActionModuleIds").Where(affected.Contains))
                    if (chapters.GetValueOrDefault(id) != ManualChapter.Action && modules.TryGetValue(id, out var bound))
                        throw Bound(changed, bound, setting, ManualChapter.Action);
                foreach (var id in Ids(root, "FaultModuleIds").Where(affected.Contains))
                    if (chapters.GetValueOrDefault(id) != ManualChapter.Fault && modules.TryGetValue(id, out var bound))
                        throw Bound(changed, bound, setting, ManualChapter.Fault);
            }
            catch (JsonException)
            {
                // A corrupt unrelated binding must not block maintenance of otherwise independent modules.
            }
        }
    }

    private static HashSet<int> ReadBoundIds(ManualStudioDbContext db)
    {
        var result = new HashSet<int>();
        foreach (var setting in db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(BindingPrefix)).ToList())
        {
            try
            {
                using var document = JsonDocument.Parse(setting.Value);
                result.UnionWith(Ids(document.RootElement, "ActionModuleIds"));
                result.UnionWith(Ids(document.RootElement, "FaultModuleIds"));
            }
            catch (JsonException)
            {
                // Invalid bindings are reported by SixChapterManualService when that machine is opened.
            }
        }
        return result;
    }

    private static IEnumerable<int> Ids(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(property, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _)).Select(value => value.GetInt32())
            : [];

    private static InvalidOperationException Bound(Module changed, Module bound, AppSetting setting, ManualChapter chapter)
    {
        var machine = setting.Key[BindingPrefix.Length..];
        var subject = changed.Id == bound.Id ? $"模块「{changed.Title}」" : $"修改模块「{changed.Title}」会影响派生模块「{bound.Title}」，后者";
        return new InvalidOperationException($"{subject}仍被机型 Id={machine} 的第 {(int)chapter} 章绑定，请先解除绑定后再修改分类。");
    }

    internal static bool IsPerManual(Module module) =>
        module.Key.StartsWith("manual.", StringComparison.OrdinalIgnoreCase)
        || module.Key.StartsWith("six.spec.", StringComparison.OrdinalIgnoreCase)
        || module.Key.Contains(".local.", StringComparison.OrdinalIgnoreCase)
        || module.Key.Contains(".imp.", StringComparison.OrdinalIgnoreCase);

    private static bool HasAnyPrefix(string key, params string[] prefixes) => prefixes.Any(prefix => HasPrefix(key, prefix));

    private static bool HasPrefix(string key, string prefix) =>
        key.Equals(prefix, StringComparison.OrdinalIgnoreCase)
        || key.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase);

    private static void ValidateChapter(ManualChapter chapter)
    {
        if (!Enum.IsDefined(chapter))
            throw new ArgumentOutOfRangeException(nameof(chapter));
    }
}
