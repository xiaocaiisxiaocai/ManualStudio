using ManualStudio.Core.Content;
using ManualStudio.Core.Json;
using ManualStudio.Core.Model;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data;

/// <summary>Creates short-lived contexts; the desktop app opens one per operation.</summary>
public sealed class DataContextFactory(AppPaths paths)
{
    private readonly DbContextOptions<ManualStudioDbContext> _options = ManualStudioDbContext.CreateOptions(paths.DatabasePath);

    public ManualStudioDbContext Create() => new(_options);
}

internal static class DataHelpers
{
    /// <summary>Loads every machine (there are few) and builds the lineage of one of them.</summary>
    public static MachineLineage LoadLineage(ManualStudioDbContext db, int machineId)
    {
        var machines = db.Machines.AsNoTracking().Include(m => m.Series).ToDictionary(m => m.Id);
        if (!machines.TryGetValue(machineId, out var machine))
            throw new InvalidOperationException($"找不到機型（Id={machineId}）。");
        return MachineLineage.Build(machine, id => machines.GetValueOrDefault(id));
    }

    /// <summary>
    /// Writes new content into a tracked module. A real change bumps the version and records a revision;
    /// returns false when nothing changed.
    /// </summary>
    public static bool ApplyContent(ManualStudioDbContext db, Module module, string title, List<Block> blocks,
        Condition? condition, string? author, string? note)
    {
        var unchanged = module.Title == title
            && ManualJson.Serialize(module.Blocks) == ManualJson.Serialize(blocks)
            && ManualJson.Serialize(module.Condition) == ManualJson.Serialize(condition);
        if (unchanged)
            return false;

        module.Title = title;
        module.Blocks = blocks.Select(b => b.Clone()).ToList();
        module.Condition = condition?.Clone();
        module.Version++;
        module.UpdatedAt = DateTime.Now;
        module.UpdatedBy = author;
        db.ModuleRevisions.Add(ModuleRevision.Of(module, author, note));
        return true;
    }
}
