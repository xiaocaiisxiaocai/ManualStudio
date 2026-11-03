namespace ManualStudio.Core.Model;

/// <summary>Read access to library modules, independent of storage.</summary>
public interface IModuleSource
{
    Module? GetModule(int id);
    ModuleRevision? GetRevision(int moduleId, int version);
    IReadOnlyList<Module> FindByKey(string key);
    IReadOnlyList<Module> FindByType(ModuleType type);
}

public interface IModuleStore : IModuleSource
{
    /// <summary>Stores a new module (version 1) and its first revision; assigns <see cref="Module.Id"/>.</summary>
    Module Add(Module module, string? author = null, string? note = null);
}
