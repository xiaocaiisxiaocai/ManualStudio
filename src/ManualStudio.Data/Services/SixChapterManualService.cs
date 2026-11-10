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
        var actions = ValidateModules(db, lineage, actionModuleIds ?? current.ActionModuleIds, SixChapterSection.Action)
            .Select(m => m.Id).ToList();
        var faults = ValidateModules(db, lineage, faultModuleIds ?? current.FaultModuleIds, SixChapterSection.Fault)
            .Select(m => m.Id).ToList();
        var duplicate = actions.Intersect(faults).FirstOrDefault();
        if (duplicate != 0)
            throw new InvalidOperationException($"模块（Id={duplicate}）不能同时绑定到第 2 章和第 4 章。");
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
        var chapters = ManualChapterCatalogService.ResolveAll(db);
        var requiredChapter = ChapterOf(section);
        var bindings = ReadBindings(db, machineId);
        var bound = bindings.ActionModuleIds.Concat(bindings.FaultModuleIds).ToHashSet();
        return db.Modules.AsNoTracking().ToList()
            .Where(m => chapters.GetValueOrDefault(m.Id) == requiredChapter
                && ModuleResolver.IsVisible(m, lineage)
                && Condition.Allows(m.Condition, lineage.Features)
                && (!ManualChapterCatalogService.IsPerManual(m) || bound.Contains(m.Id)))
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
        var resolver = new ModuleResolver(store);
        var chapters = ManualChapterCatalogService.ResolveAll(db);
        var templateWarnings = new List<string>();
        var safetyKeys = EligibleDefaults(SafetyKeys, ManualChapter.Safety, 1, resolver, lineage, chapters, templateWarnings);
        var maintenanceKeys = EligibleDefaults(MaintenanceKeys, ManualChapter.Maintenance, 5, resolver, lineage, chapters, templateWarnings);
        var template = DefaultTemplate(safetyKeys, maintenanceKeys);
        var built = ManualBuilder.Build(template, lineage, store, title.Trim(), manualNo?.Trim() ?? "");
        var warnings = built.Warnings.Concat(templateWarnings).ToList();
        var roots = built.Manual.Roots.OrderBy(n => n.SortOrder).ToList();

        var sourceSpec = resolver.ResolveKey("spec.basic", lineage);
        var sourceSpecRejected = false;
        if (sourceSpec is not null && (chapters.GetValueOrDefault(sourceSpec.Id) != ManualChapter.Safety
            || !Condition.Allows(sourceSpec.Condition, lineage.Features)))
        {
            warnings.Add($"预置模块「{sourceSpec.Title}」（spec.basic）当前分类或适用条件不符合第 1 章，未复制其内容。");
            sourceSpec = null;
            sourceSpecRejected = true;
        }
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
        if (sourceSpec is null && !sourceSpecRejected)
            warnings.Add("模块库中找不到「spec.basic」，已建立空白的本册机型规格模块。");

        AddBindings(db, built.Manual, roots[1], lineage, bindings.ActionModuleIds, SixChapterSection.Action, warnings);
        AddBindings(db, built.Manual, roots[3], lineage, bindings.FaultModuleIds, SixChapterSection.Fault, warnings);
        if (bindings.ActionModuleIds.Count == 0)
            warnings.Add("第 2 章还没有默认内容，可在「维护与配置 → 机型常用章节」勾选。");
        if (bindings.FaultModuleIds.Count == 0)
            warnings.Add("第 4 章还没有默认内容，可在「维护与配置 → 机型常用章节」勾选。");

        db.Manuals.Add(built.Manual);
        db.SaveChanges();
        db.Settings.Add(new AppSetting { Key = $"manual.chapter.{built.Manual.Id}.3", Value = roots[2].Title ?? "" });
        db.Settings.Add(new AppSetting { Key = $"manual.chapter.{built.Manual.Id}.6", Value = roots[5].Title ?? "" });
        db.SaveChanges();
        transaction.Commit();
        return new SixChapterCreateResult(built.Manual, warnings, bindings);
    }

    /// <summary>
    /// Chapter titles as printed in the manual. They are manual content, so they are Traditional Chinese like the rest of
    /// the zh-TW text; the Simplified UI labels for the same chapters live in the desktop project.
    /// </summary>
    public static readonly IReadOnlyList<string> ChapterTitles =
        ["安全與預防", "動作概述", "人機介面操作說明", "故障訊息及排除方法", "維護與保養", "耗材與清單"];

    private static ManualTemplate DefaultTemplate(IReadOnlyList<string> safetyKeys, IReadOnlyList<string> maintenanceKeys) => new()
    {
        Name = "六章操作说明书",
        Description = $"内建六章结构 v{CurrentTemplateVersion}",
        Nodes =
        [
            Chapter(ChapterTitles[0], safetyKeys.Select(ModuleNode).ToList()),
            Chapter(ChapterTitles[1], []),
            Chapter(ChapterTitles[2], []),
            Chapter(ChapterTitles[3], []),
            Chapter(ChapterTitles[4], maintenanceKeys.Select(ModuleNode).ToList()),
            Chapter(ChapterTitles[5], []),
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
        var chapters = ManualChapterCatalogService.ResolveAll(db);
        var requiredChapter = ChapterOf(section);
        var modules = db.Modules.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionary(m => m.Id);
        foreach (var id in ids)
        {
            if (!modules.TryGetValue(id, out var module))
            {
                warnings.Add($"第 {(int)section} 章绑定的模块 Id={id} 已不存在，已略过。");
                continue;
            }
            var actualChapter = chapters.GetValueOrDefault(module.Id);
            if (actualChapter != requiredChapter)
            {
                warnings.Add($"模块「{module.Title}」当前分类为{ChapterLabel(actualChapter)}，不能用于第 {(int)section} 章，已略过。");
                continue;
            }
            if (!ModuleResolver.IsVisible(module, lineage))
            {
                warnings.Add($"模块「{module.Title}」不适用于当前机型，已从第 {(int)section} 章略过。");
                continue;
            }
            if (!Condition.Allows(module.Condition, lineage.Features))
            {
                warnings.Add($"模块「{module.Title}」的适用条件不符合当前机型，已从第 {(int)section} 章略过。");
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
        var chapters = ManualChapterCatalogService.ResolveAll(db).ToDictionary(pair => pair.Key, pair => pair.Value);
        var requiredChapter = ChapterOf(section);
        foreach (var id in distinct)
        {
            if (!modules.TryGetValue(id, out var module))
                throw new InvalidOperationException($"找不到模块（Id={id}）。");
            if (!ModuleResolver.IsVisible(module, lineage))
                throw new InvalidOperationException($"模块「{module.Title}」不适用于当前机型。");
            if (!Condition.Allows(module.Condition, lineage.Features))
                throw new InvalidOperationException($"模块「{module.Title}」的适用条件不符合当前机型。");
            var actualChapter = chapters.GetValueOrDefault(module.Id);
            if (actualChapter == ManualChapter.Unclassified)
            {
                ManualChapterCatalogService.SetChapter(db, module.Id, requiredChapter);
                chapters[module.Id] = requiredChapter;
            }
            else if (actualChapter != requiredChapter)
            {
                throw new InvalidOperationException($"模块「{module.Title}」已归入第 {(int)actualChapter} 章，不能绑定到第 {(int)section} 章。");
            }
        }
        return distinct.Select(id => modules[id]).ToList();
    }

    private static ManualChapter ChapterOf(SixChapterSection section) => section switch
    {
        SixChapterSection.Action => ManualChapter.Action,
        SixChapterSection.Fault => ManualChapter.Fault,
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };

    private static IReadOnlyList<string> EligibleDefaults(IEnumerable<string> keys, ManualChapter requiredChapter, int chapterNumber,
        ModuleResolver resolver, MachineLineage lineage, IReadOnlyDictionary<int, ManualChapter> chapters, List<string> warnings)
    {
        var result = new List<string>();
        foreach (var key in keys)
        {
            var module = resolver.ResolveKey(key, lineage);
            if (module is null)
            {
                result.Add(key); // Preserve ManualBuilder's existing missing-module warning.
                continue;
            }
            var actualChapter = chapters.GetValueOrDefault(module.Id);
            if (actualChapter != requiredChapter)
            {
                warnings.Add($"预置模块「{module.Title}」（{key}）当前分类为{ChapterLabel(actualChapter)}，未带入第 {chapterNumber} 章。");
                continue;
            }
            result.Add(key);
        }
        return result;
    }

    private static string ChapterLabel(ManualChapter chapter) =>
        chapter == ManualChapter.Unclassified ? "「未分类」" : $"「第 {(int)chapter} 章」";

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
