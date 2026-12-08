using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Model;
using ManualStudio.Review;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data.Services;

public sealed record ManualSummary(int Id, string Title, string ManualNo, string Version, string MachineCode, string MachineName, DateTime UpdatedAt);

/// <summary>The content a manual node currently shows: the pinned revision for references, otherwise the latest version.</summary>
public sealed record NodeContent(Module Module, int Version, string Title, List<Block> Blocks, Condition? Condition)
{
    public bool IsOutdated => Version < Module.Version;
}

/// <summary>A machine copy of a library module, the library version it was made from, and the library module now.</summary>
public sealed record LibraryOrigin(Module Copy, Module Library, ModuleRevision? BasedOn);

/// <summary>Manual lifecycle and the workbench operations that touch both a manual and the library.</summary>
public sealed class ManualService(DataContextFactory factory, SettingsService settings, AssetStore assets)
{
    /// <summary>For a node showing a machine copy of a library module (an override); null for anything else.</summary>
    public LibraryOrigin? LibraryOrigin(ManualNode node)
    {
        using var db = factory.Create();
        var copy = db.Modules.AsNoTracking().FirstOrDefault(m => m.Id == node.ModuleId);
        if (copy?.BaseModuleId is not int baseId || db.Modules.AsNoTracking().FirstOrDefault(m => m.Id == baseId) is not { } library)
            return null;
        var basedOn = copy.BaseVersion is int version
            ? db.ModuleRevisions.AsNoTracking().FirstOrDefault(r => r.ModuleId == baseId && r.Version == version)
            : null;
        return new LibraryOrigin(copy, library, basedOn);
    }

    public IReadOnlyList<ManualSummary> List()
    {
        using var db = factory.Create();
        var machines = db.Machines.AsNoTracking().Include(machine => machine.Series).ToDictionary(machine => machine.Id);
        var globals = settings.GlobalVariables();
        return db.Manuals.AsNoTracking()
            .OrderByDescending(m => m.UpdatedAt)
            .ToList()
            .Select(manual =>
            {
                var machine = machines[manual.MachineId];
                var lineage = MachineLineage.Build(machine, id => machines.GetValueOrDefault(id));
                return new ManualSummary(manual.Id, ManualTitles.Resolve(manual, lineage, globals), manual.ManualNo,
                    manual.Version, machine.Code, machine.Name, manual.UpdatedAt);
            }).ToList();
    }

    public IReadOnlyList<ManualTemplate> Templates()
    {
        using var db = factory.Create();
        return db.Templates.AsNoTracking().OrderBy(t => t.Name).ToList();
    }

    public BuildResult Create(int machineId, int templateId, string title, string manualNo)
    {
        using var db = factory.Create();
        var template = db.Templates.AsNoTracking().FirstOrDefault(t => t.Id == templateId)
            ?? throw new InvalidOperationException("找不到所選的骨架。");
        var lineage = DataHelpers.LoadLineage(db, machineId);
        var result = ManualBuilder.Build(template, lineage, new EfModuleStore(db), title, manualNo);
        db.Manuals.Add(result.Manual);
        db.SaveChanges();
        return result;
    }

    /// <summary>Loads a manual with its whole node tree, detached from any context.</summary>
    public Manual? Load(int manualId)
    {
        using var db = factory.Create();
        var manual = db.Manuals.AsNoTracking()
            .Include(m => m.Machine).ThenInclude(m => m!.Series)
            .FirstOrDefault(m => m.Id == manualId);
        if (manual is null)
            return null;

        var nodes = db.ManualNodes.AsNoTracking().Where(n => n.ManualId == manualId).ToList();
        var byId = nodes.ToDictionary(n => n.Id);
        foreach (var node in nodes)
        {
            node.Parent = null;
            node.Children = [];
        }
        foreach (var node in nodes)
        {
            if (node.ParentId is int parentId && byId.TryGetValue(parentId, out var parent))
            {
                node.Parent = parent;
                parent.Children.Add(node);
            }
        }
        manual.Nodes = nodes;
        return manual;
    }

    /// <summary>
    /// Writes the manual's fields and replaces its node rows with the in-memory tree.
    /// Node ids are reassigned, so callers must re-render afterwards.
    /// </summary>
    public void SaveStructure(Manual manual)
    {
        using var state = new ManualObjectState(manual);
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var next = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        SaveStructureCore(db, manual);
        transaction.Commit();
        manual.UpdatedAt = next;
        state.Complete();
    }

    /// <summary>
    /// The actual rewrite, inside a context the caller already owns, so a module copy and the node rows can commit
    /// (or roll back) together.
    /// </summary>
    private static void SaveStructureCore(ManualStudioDbContext db, Manual manual)
    {
        var chapterTargets = ManualChapterLocator.CaptureTargets(db, manual);
        db.ManualNodes.Where(n => n.ManualId == manual.Id).ExecuteDelete();
        SaveMetadata(db, manual);
        foreach (var node in manual.Nodes)
        {
            node.Id = 0;
            node.ManualId = manual.Id;
            node.ParentId = null;
        }
        db.ManualNodes.AddRange(manual.Nodes);
        db.SaveChanges();
        foreach (var (number, node) in chapterTargets)
            ManualChapterLocator.Bind(db, manual.Id, number, node);
        db.SaveChanges();
    }

    private static void SaveMetadata(ManualStudioDbContext db, Manual manual) =>
        db.Manuals.Where(m => m.Id == manual.Id).ExecuteUpdate(s => s
            .SetProperty(m => m.Title, manual.Title)
            .SetProperty(m => m.ManualNo, manual.ManualNo)
            .SetProperty(m => m.Version, manual.Version));

    /// <summary>
    /// 全部转为繁体: converts the manual title, chapter titles and the text of every section the manual shows with OpenCC
    /// (<see cref="LegacyTitleUpgrade.Convert"/>, which keeps <c>{變數}</c> and 「…」). Shared sections are converted too:
    /// every manual is Traditional Chinese. HMI labels and parts lists stay exactly as printed. Returns the number of
    /// sections that changed; each change is a new content version.
    /// </summary>
    public int ConvertToTraditional(Manual manual, string? author)
    {
        using var state = new ManualObjectState(manual);
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var next = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        var moduleIds = manual.Nodes.Where(n => n.ModuleId is not null).Select(n => n.ModuleId!.Value).Distinct().ToList();
        var changed = 0;
        foreach (var module in db.Modules.Where(m => moduleIds.Contains(m.Id)).ToList())
        {
            var blocks = module.CloneBlocks();
            if (module.Type != ModuleType.Bom)
                foreach (var block in blocks)
                    block.MapTexts(LegacyTitleUpgrade.Convert);
            if (DataHelpers.ApplyContent(db, module, LegacyTitleUpgrade.Convert(module.Title), blocks, module.Condition, author, "转为繁体"))
            {
                ManualWriteGuard.InvalidateReferences(db, module.Id, manual.Id);
                changed++;
            }
        }
        db.SaveChanges();
        manual.Title = LegacyTitleUpgrade.Convert(manual.Title);
        foreach (var chapter in manual.Nodes.Where(n => n.Kind == NodeKind.Chapter && n.Title is not null))
            chapter.Title = LegacyTitleUpgrade.Convert(chapter.Title!);
        SaveStructureCore(db, manual);
        transaction.Commit();
        manual.UpdatedAt = next;
        state.Complete();
        AppLog.For("Data").LogInformation("手册「{Title}」转为繁体：{Count} 节内容有改动", manual.Title, changed);
        return changed;
    }

    public void Delete(int manualId)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var moduleIds = db.ManualNodes.AsNoTracking()
            .Where(n => n.ManualId == manualId && n.ModuleId != null)
            .Select(n => n.ModuleId!.Value)
            .Distinct()
            .ToList();
        db.Manuals.Where(m => m.Id == manualId).ExecuteDelete();
        var chapterPrefix = $"manual.chapter.{manualId}.";
        db.Settings.Where(s => s.Key.StartsWith(chapterPrefix)).ExecuteDelete();
        if (moduleIds.Count > 0)
        {
            // Fixed-point loop handles derived chains among per-manual modules while respecting bindings and skeletons.
            var remaining = db.Modules.AsNoTracking().Where(m => moduleIds.Contains(m.Id)).ToList()
                .Where(ManualChapterCatalogService.IsPerManual)
                .ToList();
            bool removedAny;
            do
            {
                removedAny = false;
                for (var i = remaining.Count - 1; i >= 0; i--)
                {
                    var candidate = remaining[i];
                    if (db.ManualNodes.Any(n => n.ModuleId == candidate.Id)
                        || db.Modules.Any(m => m.BaseModuleId == candidate.Id)
                        || LibraryService.HasBindingDependency(db, candidate.Id, out _)
                        || LibraryService.IsReferencedByTemplate(db, candidate))
                        continue;
                    db.Modules.Where(m => m.Id == candidate.Id).ExecuteDelete();
                    db.Settings.Where(s => s.Key == ManualChapterCatalogService.SettingPrefix + candidate.Id).ExecuteDelete();
                    remaining.RemoveAt(i);
                    removedAny = true;
                }
            }
            while (removedAny);
        }
        transaction.Commit();
    }

    /// <summary>
    /// Renders the manual and appends the rule-based proofreading findings.
    /// </summary>
    public RenderResult Render(Manual manual)
    {
        using var db = factory.Create();
        var lineage = DataHelpers.LoadLineage(db, manual.MachineId);
        var store = new EfModuleStore(db);
        var options = new RenderOptions
        {
            GlobalVariables = settings.GlobalVariables(),
            AssetExists = assets.Exists,
        };
        var result = new ManualRenderer(store).Render(manual, lineage, options);


        var review = Proofreader.Check(result.Manual, lineage, new ProofreadOptions
        {
            KnownMachineCodes = db.Machines.AsNoTracking().Select(m => m.Code).ToList(),
            OcrIgnore = settings.OcrIgnore(),
        });
        return result with { Issues = [.. result.Issues, .. review] };
    }

    /// <summary>
    /// Modules of this manual that are maintained in the module library rather than in the manual: builtin and series
    /// content, and machine content another manual also uses. Per-manual content (imported, written in this manual, the
    /// parts list) is not shared and is edited in place.
    /// </summary>
    public IReadOnlySet<int> SharedModuleIds(Manual manual)
    {
        var ids = manual.Nodes.Where(n => n.ModuleId is not null).Select(n => n.ModuleId!.Value).Distinct().ToList();
        using var db = factory.Create();
        var modules = db.Modules.AsNoTracking().Where(m => ids.Contains(m.Id)).ToList();
        var usedElsewhere = db.ManualNodes.AsNoTracking()
            .Where(n => n.ModuleId != null && ids.Contains(n.ModuleId.Value) && n.ManualId != manual.Id)
            .Select(n => n.ModuleId!.Value).Distinct().ToHashSet();
        return modules
            .Where(m => !ManualChapterCatalogService.IsPerManual(m) && (m.Scope != ModuleScope.Machine || usedElsewhere.Contains(m.Id)))
            .Select(m => m.Id).ToHashSet();
    }

    public NodeContent? LoadNodeContent(ManualNode node)
    {
        using var db = factory.Create();
        var module = db.Modules.AsNoTracking().FirstOrDefault(m => m.Id == node.ModuleId);
        if (module is null)
            return null;
        if (node.PinnedVersion is int pinned && pinned != module.Version
            && db.ModuleRevisions.AsNoTracking().FirstOrDefault(r => r.ModuleId == module.Id && r.Version == pinned) is { } revision)
            return new NodeContent(module, pinned, revision.Title, revision.Blocks, revision.Condition);
        return new NodeContent(module, module.Version, module.Title, module.Blocks, module.Condition);
    }

    /// <summary>Loads content for every module node of a manual in one database round-trip instead of N+1 queries.</summary>
    public Dictionary<ManualNode, NodeContent> LoadNodeContents(Manual manual)
    {
        var nodes = manual.Nodes.Where(n => n.ModuleId is not null).ToList();
        if (nodes.Count == 0)
            return [];
        var moduleIds = nodes.Select(n => n.ModuleId!.Value).Distinct().ToList();
        using var db = factory.Create();
        var modules = db.Modules.AsNoTracking().Where(m => moduleIds.Contains(m.Id)).ToDictionary(m => m.Id);
        var pinnedKeys = nodes
            .Where(n => n.PinnedVersion is int p && modules.TryGetValue(n.ModuleId!.Value, out var m) && p != m.Version)
            .Select(n => (ModuleId: n.ModuleId!.Value, Version: n.PinnedVersion!.Value))
            .Distinct()
            .ToList();
        var revisions = new Dictionary<(int ModuleId, int Version), ModuleRevision>();
        if (pinnedKeys.Count > 0)
        {
            var pinnedModuleIds = pinnedKeys.Select(k => k.ModuleId).Distinct().ToList();
            foreach (var rev in db.ModuleRevisions.AsNoTracking().Where(r => pinnedModuleIds.Contains(r.ModuleId)).ToList())
                revisions[(rev.ModuleId, rev.Version)] = rev;
        }
        var result = new Dictionary<ManualNode, NodeContent>();
        foreach (var node in nodes)
        {
            if (!modules.TryGetValue(node.ModuleId!.Value, out var module))
                continue;
            if (node.PinnedVersion is int pinned && pinned != module.Version
                && revisions.TryGetValue((module.Id, pinned), out var revision))
                result[node] = new NodeContent(module, pinned, revision.Title, revision.Blocks, revision.Condition);
            else
                result[node] = new NodeContent(module, module.Version, module.Title, module.Blocks, module.Condition);
        }
        return result;
    }

    /// <summary>Atomically applies profile-value unification across multiple sections and stores the machine variable in one transaction.</summary>
    internal ProfileUnifyResult ApplyProfileValues(Manual manual, string? variableKey, string? variableValue,
        IReadOnlyList<(ManualNode Node, int ModuleId, bool IsShared, string Title, List<Block> Blocks, Condition? Condition, int Replacements, int Notices)> updates,
        string? author)
    {
        if (updates.Count == 0 && (variableKey is null || variableValue is null))
            return new ProfileUnifyResult(0, 0, 0);
        using var state = new ManualObjectState(manual);
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var next = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        var lineage = DataHelpers.LoadLineage(db, manual.MachineId);
        var structureChanged = false;
        int modules = 0, replacements = 0, notices = 0;
        var detachedSources = new HashSet<int>();

        foreach (var item in updates)
        {
            var module = db.Modules.Find(item.ModuleId);
            if (module is null)
                continue;
            // Never overwrite a newer shared library module with content loaded from a legacy pinned revision.
            var pinnedOlder = item.Node.PinnedVersion is int pinned && pinned != module.Version;
            if (item.IsShared && !pinnedOlder)
            {
                if (DataHelpers.ApplyContent(db, module, module.Title, item.Blocks, module.Condition, author, null))
                    ManualWriteGuard.InvalidateReferences(db, module.Id, manual.Id);
            }
            else
            {
                var usedOutsideManual = db.ManualNodes.Any(n => n.ModuleId == module.Id && n.ManualId != manual.Id);
                var usedElsewhereInManual = manual.Nodes.Any(n => n.ModuleId == module.Id && !ReferenceEquals(n, item.Node));
                var sharedElsewhere = usedOutsideManual || usedElsewhereInManual;
                if (pinnedOlder || ModuleResolver.RequiresCopyOnEdit(module, lineage) || sharedElsewhere)
                {
                    var baseVersion = item.Node.PinnedVersion ?? module.Version;
                    var copy = ModuleEditing.CreateMachineCopy(module, baseVersion, lineage, item.Title, item.Blocks, item.Condition, trackBase: true);
                    if (sharedElsewhere) copy.Key = $"manual.{manual.Id}.edit.{Guid.NewGuid():N}";
                    var created = new EfModuleStore(db).Add(copy, author, $"由「{module.Title}」v{baseVersion} 建立本機型版本");
                    ModuleEditing.Attach(item.Node, created);
                    structureChanged = true;
                    if (!usedOutsideManual && ManualChapterCatalogService.IsPerManual(module))
                        detachedSources.Add(module.Id);
                }
                else
                {
                    DataHelpers.ApplyContent(db, module, item.Title, item.Blocks, item.Condition, author, null);
                    if (item.Node.PinnedVersion is not null)
                    {
                        item.Node.PinnedVersion = null;
                        structureChanged = true;
                    }
                }
            }
            modules++;
            replacements += item.Replacements;
            notices += item.Notices;
        }

        if (structureChanged)
            SaveStructureCore(db, manual);
        foreach (var sourceId in detachedSources)
        {
            var source = db.Modules.AsNoTracking().FirstOrDefault(m => m.Id == sourceId);
            if (source is not null
                && !db.ManualNodes.Any(n => n.ModuleId == sourceId)
                && !db.Modules.Any(m => m.BaseModuleId == sourceId)
                && !LibraryService.HasBindingDependency(db, sourceId, out _)
                && !LibraryService.IsReferencedByTemplate(db, source))
            {
                db.Modules.Where(m => m.Id == sourceId).ExecuteDelete();
                db.Settings.Where(s => s.Key == ManualChapterCatalogService.SettingPrefix + sourceId).ExecuteDelete();
            }
        }
        if (variableKey is not null && variableValue is not null)
        {
            var machine = db.Machines.Find(manual.MachineId) ?? throw new InvalidOperationException("找不到機型。");
            var variables = new Dictionary<string, string>(machine.Variables) { [variableKey] = variableValue };
            machine.Variables = variables;
            machine.UpdatedAt = DateTime.Now;
        }
        db.SaveChanges();
        transaction.Commit();
        manual.UpdatedAt = next;
        state.Complete();
        return new ProfileUnifyResult(modules, replacements, notices);
    }

    /// <summary>
    /// Saves content edited from the workbench. Content the machine does not own (builtin, series or a base machine's)
    /// is never changed in place: a machine-scope override is created and the node switches to it.
    /// </summary>
    public Module SaveNodeContent(Manual manual, ManualNode node, string title, List<Block> blocks, Condition? condition, string? author,
        IReadOnlyDictionary<string, string>? filledValues = null)
    {
        using var state = new ManualObjectState(manual);
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var next = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        var module = db.Modules.Find(node.ModuleId) ?? throw new InvalidOperationException("模組已被刪除。");
        var lineage = DataHelpers.LoadLineage(db, manual.MachineId);
        Module result;
        var shared = db.ManualNodes.Any(n => n.ModuleId == module.Id && n.Id != node.Id);
        if (ModuleResolver.RequiresCopyOnEdit(module, lineage) || shared)
        {
            var baseVersion = node.PinnedVersion ?? module.Version;
            var copy = ModuleEditing.CreateMachineCopy(module, baseVersion, lineage, title, blocks, condition, trackBase: true);
            if (shared) copy.Key = $"manual.{manual.Id}.edit.{Guid.NewGuid():N}";
            result = new EfModuleStore(db).Add(copy, author, $"由「{module.Title}」v{baseVersion} 建立本機型版本");
            AppLog.For("Data").LogInformation("为机型 {Machine} 建立「{Title}」的本机型版本（来自 {Key} v{Version}）",
                lineage.Machine.Code, module.Title, module.Key, baseVersion);
            ModuleEditing.Attach(node, result);
            SaveStructureCore(db, manual);
        }
        else
        {
            DataHelpers.ApplyContent(db, module, title, blocks, condition, author, null);
            node.PinnedVersion = null;
            SaveStructureCore(db, manual);
            db.SaveChanges();
            result = module;
        }
        var current = ManualFieldService.ApplyInContext(db, manual.Id, filledValues);
        db.SaveChanges();
        transaction.Commit();
        ManualFieldService.SyncAfterCommit(manual, current, next);
        state.Complete();
        return result;
    }

    /// <summary>Updates shared content and fields as one guarded manual operation, before any library change can commit.</summary>
    public Module SaveSharedContent(Manual manual, Module edited, string? author,
        IReadOnlyDictionary<string, string>? filledValues = null)
    {
        using var state = new ManualObjectState(manual);
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var next = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        if (!db.ManualNodes.Any(n => n.ManualId == manual.Id && n.ModuleId == edited.Id))
            throw new InvalidOperationException("这本手册已不再引用所编辑的共用内容，请重新打开手册。");
        var result = LibraryService.SaveCore(db, edited, author, excludeManualId: manual.Id);
        SaveMetadata(db, manual);
        var current = ManualFieldService.ApplyInContext(db, manual.Id, filledValues);
        db.SaveChanges();
        transaction.Commit();
        ManualFieldService.SyncAfterCommit(manual, current, next);
        state.Complete();
        return result;
    }

    /// <summary>Gives the node its own detached machine copy of what it currently shows.</summary>
    public Module ConvertToLocal(Manual manual, ManualNode node, string? author)
    {
        using var state = new ManualObjectState(manual);
        var content = LoadNodeContent(node) ?? throw new InvalidOperationException("模組已被刪除。");
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var next = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        var lineage = DataHelpers.LoadLineage(db, manual.MachineId);
        // Even a machine-owned module may be shared by another node/manual. Detach this node only.
        var copy = ModuleEditing.CreateMachineCopy(content.Module, content.Version, lineage,
            content.Title, content.Blocks.Select(b => b.Clone()).ToList(), content.Condition?.Clone(), trackBase: false);
        copy.Key = $"m{manual.MachineId}.local.{Guid.NewGuid():N}";
        var result = new EfModuleStore(db).Add(copy, author, copy.Notes);
        ModuleEditing.Attach(node, result);
        SaveStructureCore(db, manual);
        transaction.Commit();
        manual.UpdatedAt = next;
        state.Complete();
        return result;
    }

    /// <summary>Switches an override node back to its library module and deletes the override when nothing else uses it.</summary>
    public bool RevertToLibrary(Manual manual, ManualNode node)
    {
        using var state = new ManualObjectState(manual);
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var next = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        var module = db.Modules.Find(node.ModuleId);
        if (module is null || !ModuleEditing.RevertToLibrary(node, module, new EfModuleStore(db)))
            return false;
        var overrideId = module.Id;
        SaveStructureCore(db, manual);
        // The reference count is checked in the same transaction as the rewrite, so nothing can slip in between.
        if (!db.ManualNodes.Any(n => n.ModuleId == overrideId)
            && !db.Modules.Any(m => m.BaseModuleId == overrideId)
            && !LibraryService.HasBindingDependency(db, overrideId, out _)
            && !LibraryService.IsReferencedByTemplate(db, module))
        {
            db.Modules.Where(m => m.Id == overrideId).ExecuteDelete();
            db.Settings.Where(s => s.Key == ManualChapterCatalogService.SettingPrefix + overrideId).ExecuteDelete();
        }
        db.SaveChanges();
        transaction.Commit();
        manual.UpdatedAt = next;
        state.Complete();
        return true;
    }

    public void UpdateToLatest(Manual manual, ManualNode node)
    {
        using var state = new ManualObjectState(manual);
        ModuleEditing.UpdateToLatest(node);
        SaveStructure(manual);
        state.Complete();
    }

    /// <summary>Creates a machine-scope module and inserts it into the manual.</summary>
    public ManualNode AddNewModule(Manual manual, ManualNode? parent, int? index, ModuleType type, string title, string? author,
        IReadOnlyList<Block>? blocks = null)
    {
        using var state = new ManualObjectState(manual);
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var next = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        var module = new EfModuleStore(db).Add(new Module
            {
                Key = $"manual.{manual.Id}.local.{Guid.NewGuid():N}"[..32],
                Title = title,
                Type = type,
                Scope = ModuleScope.Machine,
                MachineId = manual.MachineId,
                Blocks = blocks is { Count: > 0 } ? blocks.ToList() : type == ModuleType.Screen ? [new ScreenBlock()] : [new ParagraphBlock()],
            }, author, "建立");
        var node = ManualTree.AddModule(manual, parent, module, index: index);
        node.Mode = NodeMode.Local;
        SaveStructureCore(db, manual);
        transaction.Commit();
        manual.UpdatedAt = next;
        state.Complete();
        return node;
    }

    public ManualNode AddLibraryModule(Manual manual, ManualNode? parent, int? index, int moduleId)
    {
        using var state = new ManualObjectState(manual);
        var module = factory.Create().Using(db => db.Modules.AsNoTracking().First(m => m.Id == moduleId));
        var node = ManualTree.AddModule(manual, parent, module, index: index);
        SaveStructure(manual);
        state.Complete();
        return node;
    }

    /// <summary>Saves the manual's structure as a reusable skeleton. Machine-only screens collapse into a screen slot.</summary>
    public ManualTemplate SaveAsTemplate(Manual manual, string name, string? description)
    {
        name = name.Trim();
        using var db = factory.Create();
        if (db.Templates.Any(t => t.Name == name))
            throw new InvalidOperationException($"骨架「{name}」已存在。");
        var modules = db.Modules.AsNoTracking().ToDictionary(m => m.Id);
        var sharedKeys = modules.Values.Where(m => m.Scope != ModuleScope.Machine).Select(m => m.Key).ToHashSet();

        List<TemplateNode> Convert(IEnumerable<ManualNode> nodes)
        {
            var result = new List<TemplateNode>();
            foreach (var node in nodes)
            {
                if (node.Kind == NodeKind.Chapter)
                {
                    result.Add(new TemplateNode { Kind = NodeKind.Chapter, Title = node.Title, Numbered = node.Numbered, Children = Convert(node.OrderedChildren) });
                    continue;
                }
                if (node.ModuleId is not int id || !modules.TryGetValue(id, out var module))
                    continue;
                if (module.Scope == ModuleScope.Machine && module.Type == ModuleType.Screen && !sharedKeys.Contains(module.Key))
                {
                    if (!result.Any(n => n.Kind == NodeKind.Slot && n.SlotType == ModuleType.Screen))
                        result.Add(new TemplateNode { Kind = NodeKind.Slot, SlotType = ModuleType.Screen, Numbered = node.Numbered });
                    continue;
                }
                result.Add(new TemplateNode { Kind = NodeKind.Module, ModuleKey = module.Key, Numbered = node.Numbered });
            }
            return result;
        }

        var template = new ManualTemplate
        {
            Name = name,
            SeriesId = db.Machines.Find(manual.MachineId)?.SeriesId,
            Description = description,
            Nodes = Convert(manual.Roots),
        };
        db.Templates.Add(template);
        db.SaveChanges();
        return template;
    }

    public ManualSnapshot CreateSnapshot(Manual manual, RenderedManual rendered, string? note)
        => CreateSnapshots(manual, [(rendered, note)]).Single();

    /// <summary>Records all snapshots of one formal release in one transaction so a failure never leaves partial state.</summary>
    public IReadOnlyList<ManualSnapshot> CreateSnapshots(Manual manual, IReadOnlyList<(RenderedManual Manual, string? Note)> releases)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var snapshots = releases.Select(release => new ManualSnapshot
        {
            ManualId = manual.Id,
            Version = manual.Version,
            Content = ManualSnapshotContent.Serialize(release.Manual),
            Note = release.Note,
        }).ToList();
        db.Snapshots.AddRange(snapshots);
        db.SaveChanges();
        transaction.Commit();
        return snapshots;
    }

    public IReadOnlyList<ManualSnapshot> Snapshots(int manualId)
    {
        using var db = factory.Create();
        return db.Snapshots.AsNoTracking().Where(s => s.ManualId == manualId).OrderByDescending(s => s.CreatedAt).ToList();
    }

    /// <summary>Formal releases of a manual, newest first.</summary>
    public IReadOnlyList<ManualSnapshot> Releases(int manualId) =>
        Snapshots(manualId)
            .Where(s => s.Note?.StartsWith(ReleaseRules.FormalNotePrefix, StringComparison.Ordinal) == true)
            .ToList();


    /// <summary>The manual exactly as it was released (numbering and variables of that day).</summary>
    public static RenderedManual ReadSnapshot(ManualSnapshot snapshot) => ManualSnapshotContent.Deserialize(snapshot.Content);
}

internal static class ContextExtensions
{
    public static T Using<T>(this ManualStudioDbContext db, Func<ManualStudioDbContext, T> action)
    {
        using (db)
            return action(db);
    }
}
