using ManualStudio.Core.Model;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data;

/// <summary><see cref="IModuleStore"/> over one database context.</summary>
public sealed class EfModuleStore(ManualStudioDbContext db) : IModuleStore
{
    public Module? GetModule(int id) => db.Modules.Find(id);

    public ModuleRevision? GetRevision(int moduleId, int version) =>
        db.ModuleRevisions.AsNoTracking().FirstOrDefault(r => r.ModuleId == moduleId && r.Version == version);

    public IReadOnlyList<Module> FindByKey(string key) => db.Modules.Where(m => m.Key == key).ToList();

    public IReadOnlyList<Module> FindByType(ModuleType type) => db.Modules.Where(m => m.Type == type).ToList();

    public Module Add(Module module, string? author = null, string? note = null)
    {
        var ownsTransaction = db.Database.CurrentTransaction is null;
        using var transaction = ownsTransaction ? db.Database.BeginTransaction() : null;
        module.Id = 0;
        module.Version = 1;
        module.UpdatedAt = DateTime.Now;
        module.UpdatedBy = author;
        try
        {
            db.Modules.Add(module);
            db.SaveChanges();
            db.ModuleRevisions.Add(ModuleRevision.Of(module, author, note));
            db.SaveChanges();
            transaction?.Commit();
            return module;
        }
        catch
        {
            transaction?.Rollback();
            throw;
        }
    }
}
