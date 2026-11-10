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

/// <summary>Manual lifecycle and the workbench operations that touch both a manual and the library.</summary>
/// <summary>A machine copy of a library module, the library version it was made from, and the library module now.</summary>
public sealed record LibraryOrigin(Module Copy, Module Library, ModuleRevision? BasedOn);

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
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        SaveStructureCore(db, manual);
        transaction.Commit();
    }

    /// <summary>
    /// The actual rewrite, inside a context the caller already owns, so a module copy and the node rows can commit
    /// (or roll back) together.
    /// </summary>
    private static void SaveStructureCore(ManualStudioDbContext db, Manual manual)
    {
        var chapterSettings = db.Settings.Where(s => s.Key.StartsWith($"manual.chapter.{manual.Id}.")).ToList();
        if (chapterSettings.Count > 0)
        {
            var previousRoots = db.ManualNodes.AsNoTracking().Where(n => n.ManualId == manual.Id && n.ParentId == null).ToList();
            foreach (var setting in chapterSettings)
            {
                var previous = previousRoots.SingleOrDefault(n => n.Title == setting.Value);
                var current = previous is null ? null : manual.Nodes.FirstOrDefault(n => n.Id == previous.Id);
                if (current is not null && current.Parent is null) setting.Value = current.Title ?? "";
            }
        }
        db.ManualNodes.Where(n => n.ManualId == manual.Id).ExecuteDelete();
        manual.UpdatedAt = DateTime.Now;
        db.Manuals.Where(m => m.Id == manual.Id).ExecuteUpdate(s => s
            .SetProperty(m => m.Title, manual.Title)
            .SetProperty(m => m.ManualNo, manual.ManualNo)
            .SetProperty(m => m.Version, manual.Version)
            .SetProperty(m => m.UpdatedAt, manual.UpdatedAt));
        foreach (var node in manual.Nodes)
        {
            node.Id = 0;
            node.ManualId = manual.Id;
            node.ParentId = null;
        }
        db.ManualNodes.AddRange(manual.Nodes);
        db.SaveChanges();
    }

    public void Delete(int manualId)
    {
        using var db = factory.Create();
        db.Manuals.Where(m => m.Id == manualId).ExecuteDelete();
    }

    /// <summary>
    /// Renders the manual in a language (translations from the translation memory) and adds the glossary appendix.
    /// The source language also gets the rule-based proofreading findings.
    /// </summary>
    public RenderResult Render(Manual manual, string language = ManualLanguages.Source)
    {
        using var db = factory.Create();
        var lineage = DataHelpers.LoadLineage(db, manual.MachineId);
        var store = new EfModuleStore(db);
        var options = new RenderOptions
        {
            GlobalVariables = settings.GlobalVariables(),
            AssetExists = assets.Exists,
            Translations = language == ManualLanguages.Source ? null : TranslationService.CreateLookup(db, language),
        };
        var result = new ManualRenderer(store).Render(manual, lineage, options);

        var sources = ManualSegments.Collect(manual, lineage, store, options).Select(s => s.Text);
        result.Manual.Glossary.AddRange(TranslationService.Glossary(sources, db.Terms.AsNoTracking().ToList(), language));
        if (language != ManualLanguages.Source)
            return result;

        var review = Proofreader.Check(result.Manual, lineage, new ProofreadOptions
        {
            KnownMachineCodes = db.Machines.AsNoTracking().Select(m => m.Code).ToList(),
            OcrIgnore = settings.OcrIgnore(),
        });
        return result with { Issues = [.. result.Issues, .. review] };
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

    /// <summary>
    /// Saves content edited from the workbench. Content the machine does not own (builtin, series or a base machine's)
    /// is never changed in place: a machine-scope override is created and the node switches to it.
    /// </summary>
    public Module SaveNodeContent(Manual manual, ManualNode node, string title, List<Block> blocks, Condition? condition, string? author)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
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
            node.PinnedVersion = module.Version;
            SaveStructureCore(db, manual);
            db.SaveChanges();
            result = module;
        }
        transaction.Commit();
        return result;
    }

    /// <summary>Gives the node its own detached machine copy of what it currently shows.</summary>
    public Module ConvertToLocal(Manual manual, ManualNode node, string? author)
    {
        var content = LoadNodeContent(node) ?? throw new InvalidOperationException("模組已被刪除。");
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var lineage = DataHelpers.LoadLineage(db, manual.MachineId);
        // Even a machine-owned module may be shared by another node/manual. Detach this node only.
        var copy = ModuleEditing.CreateMachineCopy(content.Module, content.Version, lineage,
            content.Title, content.Blocks.Select(b => b.Clone()).ToList(), content.Condition?.Clone(), trackBase: false);
        copy.Key = $"m{manual.MachineId}.local.{Guid.NewGuid():N}";
        var result = new EfModuleStore(db).Add(copy, author, copy.Notes);
        ModuleEditing.Attach(node, result);
        SaveStructureCore(db, manual);
        transaction.Commit();
        return result;
    }

    /// <summary>Switches an override node back to its library module and deletes the override when nothing else uses it.</summary>
    public bool RevertToLibrary(Manual manual, ManualNode node)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var module = db.Modules.Find(node.ModuleId);
        if (module is null || !ModuleEditing.RevertToLibrary(node, module, new EfModuleStore(db)))
            return false;
        var overrideId = module.Id;
        SaveStructureCore(db, manual);
        // The reference count is checked in the same transaction as the rewrite, so nothing can slip in between.
        if (!db.ManualNodes.Any(n => n.ModuleId == overrideId))
            db.Modules.Where(m => m.Id == overrideId).ExecuteDelete();
        db.SaveChanges();
        transaction.Commit();
        return true;
    }

    public void UpdateToLatest(Manual manual, ManualNode node)
    {
        using (var db = factory.Create())
        {
            if (db.Modules.AsNoTracking().FirstOrDefault(m => m.Id == node.ModuleId) is not { } module)
                return;
            ModuleEditing.UpdateToLatest(node, module);
        }
        SaveStructure(manual);
    }

    /// <summary>Creates a machine-scope module and inserts it into the manual.</summary>
    public ManualNode AddNewModule(Manual manual, ManualNode? parent, int? index, ModuleType type, string title, string? author,
        IReadOnlyList<Block>? blocks = null)
    {
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var module = new EfModuleStore(db).Add(new Module
            {
                Key = $"m{manual.MachineId}.{Guid.NewGuid():N}"[..20],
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
        return node;
    }

    public ManualNode AddLibraryModule(Manual manual, ManualNode? parent, int? index, int moduleId)
    {
        var module = factory.Create().Using(db => db.Modules.AsNoTracking().First(m => m.Id == moduleId));
        var node = ManualTree.AddModule(manual, parent, module, index: index);
        SaveStructure(manual);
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

    /// <summary>Records every language of one release together; a failure never leaves a partial set of snapshots.</summary>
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

    /// <summary>
    /// Formal releases of a manual, newest first. A snapshot produced by the publication ledger is only a release once its
    /// attempt completed; a database commit whose file promotion failed must not look like a delivered Word. Snapshots
    /// without a ledger link (the legacy manual export path) keep the prefix rule.
    /// </summary>
    public IReadOnlyList<ManualSnapshot> Releases(int manualId)
    {
        using var db = factory.Create();
        var linked = db.PublicationSnapshotLinks.AsNoTracking().Select(l => l.ManualSnapshotId).ToHashSet();
        var delivered = (from link in db.PublicationSnapshotLinks.AsNoTracking()
                         join attempt in db.PublicationAttempts.AsNoTracking() on link.AttemptId equals attempt.Id
                         where attempt.Status == "Completed"
                         select link.ManualSnapshotId).ToHashSet();
        return Snapshots(manualId)
            .Where(s => s.Note?.StartsWith(ReleaseRules.FormalNotePrefix, StringComparison.Ordinal) == true
                        && (!linked.Contains(s.Id) || delivered.Contains(s.Id)))
            .ToList();
    }

    /// <summary>The manual exactly as it was released (numbering, variables and translations of that day).</summary>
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
