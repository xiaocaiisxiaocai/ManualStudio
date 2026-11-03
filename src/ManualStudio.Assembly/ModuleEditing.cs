using ManualStudio.Core.Content;
using ManualStudio.Core.Model;

namespace ManualStudio.Assembly;

/// <summary>Copy-on-write rules for editing module content from inside a manual.</summary>
public static class ModuleEditing
{
    /// <summary>
    /// Creates (unsaved) a machine-scope copy of <paramref name="source"/> carrying the edited content.
    /// With <paramref name="trackBase"/> the copy is an override that remembers its library module;
    /// otherwise it is a detached local copy.
    /// </summary>
    public static Module CreateMachineCopy(Module source, int baseVersion, MachineLineage lineage,
        string title, List<Block> blocks, Condition? condition, bool trackBase)
    {
        return new Module
        {
            Key = source.Key,
            Title = title,
            Type = source.Type,
            Scope = ModuleScope.Machine,
            MachineId = lineage.Machine.Id,
            BaseModuleId = trackBase ? source.Id : null,
            BaseVersion = trackBase ? baseVersion : null,
            SortOrder = source.SortOrder,
            Blocks = blocks,
            Condition = condition,
            Notes = trackBase ? null : $"複製自「{source.Title}」v{baseVersion}",
        };
    }

    /// <summary>Points the node at a freshly stored machine copy.</summary>
    public static void Attach(ManualNode node, Module copy)
    {
        node.ModuleId = copy.Id;
        node.Mode = copy.BaseModuleId is null ? NodeMode.Local : NodeMode.Override;
        node.PinnedVersion = null;
    }

    /// <summary>Points an override node back at its library module, pinned to the library's current version.</summary>
    public static bool RevertToLibrary(ManualNode node, Module overrideModule, IModuleSource source)
    {
        if (overrideModule.BaseModuleId is not int baseId || source.GetModule(baseId) is not { } library)
            return false;
        node.ModuleId = library.Id;
        node.Mode = NodeMode.Reference;
        node.PinnedVersion = ManualTree.DefaultPin(library);
        return true;
    }

    public static void UpdateToLatest(ManualNode node, Module module)
    {
        if (node.PinnedVersion is not null)
            node.PinnedVersion = module.Version;
    }
}
