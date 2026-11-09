using System.Text.Json;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

public enum SixChapterSection
{
    Action = 2,
    Fault = 4,
}

public sealed record SixChapterBindings(
    int TemplateVersion,
    IReadOnlyList<int> ActionModuleIds,
    IReadOnlyList<int> FaultModuleIds);

public sealed record SixChapterCreateResult(
    Manual Manual,
    IReadOnlyList<string> Warnings,
    SixChapterBindings Bindings);

/// <summary>
/// The first-phase six-chapter workflow. It composes existing versioned library modules and stores only each machine's
/// chapter 2/4 defaults in Settings, so the normal template workflow remains available and no schema migration is needed.
/// </summary>
public sealed class SixChapterManualService(DataContextFactory factory)
{
    public const int CurrentTemplateVersion = 1;
    private const string BindingPrefix = "six-chapter.bindings.";

    private static readonly string[] SafetyKeys = ["safety.basic", "safety.system", "safety.touchscreen"];
    private static readonly string[] MaintenanceKeys = ["maintenance.general"];

    private static readonly IReadOnlySet<ModuleType> ActionTypes = new HashSet<ModuleType>
    {
        ModuleType.Text,
        ModuleType.Image,
    };

    private static readonly IReadOnlySet<ModuleType> FaultTypes = new HashSet<ModuleType>
    {
        ModuleType.FaultTable,
        ModuleType.SignalLight,
        ModuleType.VendorDoc,
        ModuleType.Text,
    };

    public SixChapterBindings GetBindings(int machineId)
    {
        using var db = factory.Create();
        EnsureMachine(db, machineId);
        return ReadBindings(db, machineId);
    }

    /// <summary>
    /// Saves defaults selected by the maintenance page. A null list leaves that chapter unchanged; an empty list clears it.
    /// Modules stay in the shared library and may be bound to several machines. Machine-scope modules must be visible in the
    /// target machine's lineage; builtin and applicable series modules can be shared directly.
    /// </summary>
    public SixChapterBindings SetBindings(int machineId, IReadOnlyList<int>? actionModuleIds = null,
        IReadOnlyList<int>? faultModuleIds = null)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var lineage = DataHelpers.LoadLineage(db, machineId);
        var current = ReadBindings(db, machineId);
        var actions = actionModuleIds is null
            ? current.ActionModuleIds.ToList()
            : ValidateModules(db, lineage, actionModuleIds, SixChapterSection.Action).Select(m => m.Id).ToList();
        var faults = faultModuleIds is null
            ? current.FaultModuleIds.ToList()
            : ValidateModules(db, lineage, faultModuleIds, SixChapterSection.Fault).Select(m => m.Id).ToList();
        var stored = new BindingData
        {
            TemplateVersion = CurrentTemplateVersion,
            ActionModuleIds = actions,
            FaultModuleIds = faults,
        };
        var key = BindingKey(machineId);
        var json = JsonSerializer.Serialize(stored);
        if (db.Settings.Find(key) is { } setting)
            setting.Value = json;
        else
            db.Settings.Add(new AppSetting { Key = key, Value = json });
        db.SaveChanges();
        transaction.Commit();
        return ToBindings(stored);
    }

    /// <summary>Modules the chapter 2/4 picker may offer, in the same order as the module library.</summary>
    public IReadOnlyList<Module> ListCandidates(int machineId, SixChapterSection section)
    {
        using var db = factory.Create();
        var lineage = DataHelpers.LoadLineage(db, machineId);
        var allowed = TypesOf(section);
        return db.Modules.AsNoTracking().ToList()
            .Where(m => allowed.Contains(m.Type) && ModuleResolver.IsVisible(m, lineage)
                && !m.Key.StartsWith("safety.", StringComparison.Ordinal)
                && m.Key != "maintenance.general")
            .OrderBy(m => m.SortOrder)
            .ThenBy(m => m.Title, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Creates the default Chinese six-chapter manual. Shared standards and bound source modules are pinned. The machine
    /// specification is a detached local copy, so editing it never changes another manual or the shared library.
    /// </summary>
    public SixChapterCreateResult Create(int machineId, string title, string manualNo)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new ArgumentException("手册标题不能为空。", nameof(title));
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var lineage = DataHelpers.LoadLineage(db, machineId);
        var bindings = ReadBindings(db, machineId);
        var store = new EfModuleStore(db);
        var template = DefaultTemplate();
        var built = ManualBuilder.Build(template, lineage, store, title.Trim(), manualNo?.Trim() ?? "");
        var warnings = built.Warnings.ToList();
        var roots = built.Manual.Roots.OrderBy(n => n.SortOrder).ToList();

        var resolver = new ModuleResolver(store);
        var sourceSpec = resolver.ResolveKey("spec.basic", lineage);
        var localSpec = new Module
        {
            Key = $"six.spec.{machineId}.{Guid.NewGuid():N}",
            Title = sourceSpec?.Title ?? "機型規格",
            Type = ModuleType.Spec,
            Scope = ModuleScope.Machine,
            MachineId = machineId,
            SortOrder = sourceSpec?.SortOrder ?? 0,
            Blocks = sourceSpec?.Blocks.Select(b => b.Clone()).ToList() ?? [],
            Condition = sourceSpec?.Condition?.Clone(),
            Notes = sourceSpec is null ? "六章手册的本册机型规格。" : $"本册独立复制自「{sourceSpec.Title}」v{sourceSpec.Version}",
        };
        store.Add(localSpec, "system", sourceSpec is null ? "建立六章手册机型规格" : $"复制自 {sourceSpec.Key} v{sourceSpec.Version}");
        var specNode = ManualTree.AddModule(built.Manual, roots[0], localSpec);
        specNode.Mode = NodeMode.Local;
        specNode.PinnedVersion = null;
        if (sourceSpec is null)
            warnings.Add("模块库中找不到「spec.basic」，已建立空白的本册机型规格模块。");

        AddBindings(db, built.Manual, roots[1], lineage, bindings.ActionModuleIds, SixChapterSection.Action, warnings);
        AddBindings(db, built.Manual, roots[3], lineage, bindings.FaultModuleIds, SixChapterSection.Fault, warnings);
        if (bindings.ActionModuleIds.Count == 0)
            warnings.Add("第 2 章尚未绑定动作模块，请在工作台选择库模块并保存为该机型默认。 ");
        if (bindings.FaultModuleIds.Count == 0)
            warnings.Add("第 4 章尚未绑定故障模块，请在工作台选择库模块并保存为该机型默认。 ");

        db.Manuals.Add(built.Manual);
        db.SaveChanges();
        db.Settings.Add(new AppSetting { Key = $"manual.chapter.{built.Manual.Id}.3", Value = roots[2].Title ?? "" });
        db.Settings.Add(new AppSetting { Key = $"manual.chapter.{built.Manual.Id}.6", Value = roots[5].Title ?? "" });
        db.SaveChanges();
        transaction.Commit();
        return new SixChapterCreateResult(built.Manual, warnings, bindings);
    }

    private static ManualTemplate DefaultTemplate() => new()
    {
        Name = "六章操作说明书",
        Description = $"内建六章结构 v{CurrentTemplateVersion}",
        Nodes =
        [
            Chapter("安全与预防", SafetyKeys.Select(ModuleNode).ToList()),
            Chapter("动作概述", []),
            Chapter("人机接口操作说明", []),
            Chapter("故障訊息及排除方法", []),
            Chapter("維護與保養", MaintenanceKeys.Select(ModuleNode).ToList()),
            Chapter("耗材与清单", []),
        ],
    };

    private static TemplateNode Chapter(string title, List<TemplateNode> children) => new()
    {
        Kind = NodeKind.Chapter,
        Title = title,
        Children = children,
    };

    private static TemplateNode ModuleNode(string key) => new() { Kind = NodeKind.Module, ModuleKey = key };

    private static void AddBindings(ManualStudioDbContext db, Manual manual, ManualNode chapter, MachineLineage lineage,
        IReadOnlyList<int> ids, SixChapterSection section, List<string> warnings)
    {
        var allowed = TypesOf(section);
        var modules = db.Modules.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionary(m => m.Id);
        foreach (var id in ids)
        {
            if (!modules.TryGetValue(id, out var module))
            {
                warnings.Add($"第 {(int)section} 章绑定的模块 Id={id} 已不存在，已略过。");
                continue;
            }
            if (!allowed.Contains(module.Type) || !ModuleResolver.IsVisible(module, lineage))
            {
                warnings.Add($"模块「{module.Title}」不适用于第 {(int)section} 章或当前机型，已略过。");
                continue;
            }
            var node = ManualTree.AddModule(manual, chapter, module);
            node.PinnedVersion = module.Version;
        }
    }

    private static IReadOnlyList<Module> ValidateModules(ManualStudioDbContext db, MachineLineage lineage,
        IReadOnlyList<int> ids, SixChapterSection section)
    {
        var distinct = ids.Distinct().ToList();
        var modules = db.Modules.Where(m => distinct.Contains(m.Id)).ToDictionary(m => m.Id);
        var allowed = TypesOf(section);
        foreach (var id in distinct)
        {
            if (!modules.TryGetValue(id, out var module))
                throw new InvalidOperationException($"找不到模块（Id={id}）。");
            if (!allowed.Contains(module.Type))
                throw new InvalidOperationException($"模块「{module.Title}」的类型不能用于第 {(int)section} 章。");
            if (!ModuleResolver.IsVisible(module, lineage))
                throw new InvalidOperationException($"模块「{module.Title}」不适用于当前机型。");
        }
        return distinct.Select(id => modules[id]).ToList();
    }

    private static IReadOnlySet<ModuleType> TypesOf(SixChapterSection section) => section switch
    {
        SixChapterSection.Action => ActionTypes,
        SixChapterSection.Fault => FaultTypes,
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };

    private static void EnsureMachine(ManualStudioDbContext db, int machineId)
    {
        if (!db.Machines.AsNoTracking().Any(m => m.Id == machineId))
            throw new InvalidOperationException($"找不到机型（Id={machineId}）。");
    }

    private static string BindingKey(int machineId) => BindingPrefix + machineId;

    private static SixChapterBindings ReadBindings(ManualStudioDbContext db, int machineId)
    {
        var json = db.Settings.AsNoTracking().Where(s => s.Key == BindingKey(machineId)).Select(s => s.Value).SingleOrDefault();
        if (string.IsNullOrWhiteSpace(json))
            return new SixChapterBindings(CurrentTemplateVersion, [], []);
        BindingData data;
        try
        {
            data = JsonSerializer.Deserialize<BindingData>(json) ?? throw new JsonException();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"机型 Id={machineId} 的六章默认绑定无法读取。", ex);
        }
        if (data.TemplateVersion > CurrentTemplateVersion)
            throw new InvalidDataException($"机型 Id={machineId} 的六章绑定来自较新模板 v{data.TemplateVersion}。");
        return ToBindings(data);
    }

    private static SixChapterBindings ToBindings(BindingData data) => new(
        data.TemplateVersion <= 0 ? CurrentTemplateVersion : data.TemplateVersion,
        data.ActionModuleIds.Distinct().ToList(),
        data.FaultModuleIds.Distinct().ToList());

    private sealed class BindingData
    {
        public int TemplateVersion { get; set; } = CurrentTemplateVersion;
        public List<int> ActionModuleIds { get; set; } = [];
        public List<int> FaultModuleIds { get; set; } = [];
    }
}
