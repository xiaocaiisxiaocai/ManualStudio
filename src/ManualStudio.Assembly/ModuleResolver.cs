using ManualStudio.Core.Model;

namespace ManualStudio.Assembly;

/// <summary>
/// Picks which library module a machine sees for a key: its own machine-scope module first,
/// then its base machines' (nearest first), then its series', then the builtin one.
/// </summary>
public sealed class ModuleResolver(IModuleSource source)
{
    private const int SeriesRank = 10_000;
    private const int BuiltinRank = 20_000;

    public static bool IsVisible(Module module, MachineLineage lineage) => module.Scope switch
    {
        ModuleScope.Builtin => true,
        ModuleScope.Series => module.SeriesId is not null && module.SeriesId == lineage.SeriesId,
        ModuleScope.Machine => module.MachineId is int id && lineage.Depth(id) >= 0,
        _ => false,
    };

    /// <summary>Lower is more specific.</summary>
    public static int Rank(Module module, MachineLineage lineage) => module.Scope switch
    {
        ModuleScope.Machine => module.MachineId is int id ? lineage.Depth(id) : int.MaxValue,
        ModuleScope.Series => SeriesRank,
        _ => BuiltinRank,
    };

    public Module? ResolveKey(string key, MachineLineage lineage) =>
        source.FindByKey(key)
            .Where(m => IsVisible(m, lineage))
            .OrderBy(m => Rank(m, lineage))
            .ThenBy(m => m.Id)
            .FirstOrDefault();

    /// <summary>
    /// Every visible module of a type, one per key (the most specific), skipping <paramref name="excludeKeys"/>.
    /// </summary>
    public IReadOnlyList<Module> ResolveSlot(ModuleType type, MachineLineage lineage, IReadOnlySet<string> excludeKeys) =>
        source.FindByType(type)
            .Where(m => IsVisible(m, lineage) && !excludeKeys.Contains(m.Key))
            .GroupBy(m => m.Key)
            .Select(g => g.OrderBy(m => Rank(m, lineage)).ThenBy(m => m.Id).First())
            .OrderBy(m => m.SortOrder)
            .ThenBy(m => m.Title, StringComparer.Ordinal)
            .ToList();

    /// <summary>Editing a module the machine does not own must create a machine-scope copy instead.</summary>
    public static bool RequiresCopyOnEdit(Module module, MachineLineage lineage) =>
        module.Scope != ModuleScope.Machine || module.MachineId != lineage.Machine.Id;
}
