using ManualStudio.Core.Content;
using ManualStudio.Core.Model;

namespace ManualStudio.Tests;

/// <summary>In-memory module store with the same versioning rules as the database store.</summary>
public sealed class InMemoryModuleStore : IModuleStore
{
    private readonly List<Module> _modules = [];
    private readonly List<ModuleRevision> _revisions = [];

    public Module? GetModule(int id) => _modules.FirstOrDefault(m => m.Id == id);

    public ModuleRevision? GetRevision(int moduleId, int version) =>
        _revisions.FirstOrDefault(r => r.ModuleId == moduleId && r.Version == version);

    public IReadOnlyList<Module> FindByKey(string key) => _modules.Where(m => m.Key == key).ToList();

    public IReadOnlyList<Module> FindByType(ModuleType type) => _modules.Where(m => m.Type == type).ToList();

    public Module Add(Module module, string? author = null, string? note = null)
    {
        module.Id = _modules.Count + 1;
        module.Version = 1;
        _modules.Add(module);
        _revisions.Add(ModuleRevision.Of(module, author, note));
        return module;
    }

    /// <summary>Simulates saving an edit: bumps the version and records a revision.</summary>
    public void Update(Module module, params Block[] blocks)
    {
        module.Blocks = [.. blocks];
        module.Version++;
        _revisions.Add(ModuleRevision.Of(module, null, null));
    }
}

public static class TestData
{
    public static Module Text(string key, string title, ModuleScope scope = ModuleScope.Builtin, params string[] paragraphs) => new()
    {
        Key = key,
        Title = title,
        Type = ModuleType.Text,
        Scope = scope,
        Blocks = paragraphs.Select(p => (Block)new ParagraphBlock { Text = p }).ToList(),
    };

    public static Machine Machine(int id, string code, params string[] features) => new()
    {
        Id = id,
        Code = code,
        Name = "測試機",
        Features = [.. features],
    };

    public static MachineLineage Lineage(params Machine[] chain) => new(chain);
}
