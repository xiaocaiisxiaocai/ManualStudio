using ManualStudio.Core.Model;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

public sealed class MachineService(DataContextFactory factory)
{
    public IReadOnlyList<Machine> List()
    {
        using var db = factory.Create();
        return db.Machines.AsNoTracking().Include(m => m.Series).OrderBy(m => m.Code).ToList();
    }

    public Machine? Get(int id)
    {
        using var db = factory.Create();
        return db.Machines.AsNoTracking().Include(m => m.Series).FirstOrDefault(m => m.Id == id);
    }

    public MachineLineage Lineage(int machineId)
    {
        using var db = factory.Create();
        return DataHelpers.LoadLineage(db, machineId);
    }

    public IReadOnlyList<ProductSeries> ListSeries()
    {
        using var db = factory.Create();
        return db.Series.AsNoTracking().OrderBy(s => s.Name).ToList();
    }

    public ProductSeries AddSeries(string name)
    {
        using var db = factory.Create();
        var existing = db.Series.FirstOrDefault(s => s.Name == name.Trim());
        if (existing is not null)
            return existing;
        var series = new ProductSeries { Name = name.Trim() };
        db.Series.Add(series);
        db.SaveChanges();
        return series;
    }

    public Machine Save(Machine machine)
    {
        machine.Code = machine.Code.Trim();
        machine.Name = machine.Name.Trim();
        if (machine.Code.Length == 0)
            throw new InvalidOperationException("機型代碼不能為空。");

        using var db = factory.Create();
        if (db.Machines.Any(m => m.Code == machine.Code && m.Id != machine.Id))
            throw new InvalidOperationException($"機型代碼「{machine.Code}」已存在。");
        if (machine.BaseMachineId is int baseId && CreatesCycle(db, machine.Id, baseId))
            throw new InvalidOperationException("基礎機型不能是本機型或由本機型派生的機型。");

        var entity = machine.Id == 0 ? new Machine() : db.Machines.Find(machine.Id)
            ?? throw new InvalidOperationException("機型已被刪除。");
        entity.Code = machine.Code;
        entity.Name = machine.Name;
        entity.SeriesId = machine.SeriesId;
        entity.BaseMachineId = machine.BaseMachineId;
        entity.Variables = machine.Variables
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key.Trim(), kv => kv.Value.Trim());
        entity.Features = machine.Features.Select(f => f.Trim()).Where(f => f.Length > 0).Distinct().ToList();
        entity.Mechanisms = machine.Mechanisms.Select(f => f.Trim()).Where(f => f.Length > 0).ToList();
        entity.UpdatedAt = DateTime.Now;
        if (entity.Id == 0)
            db.Machines.Add(entity);
        db.SaveChanges();
        return entity;
    }

    /// <summary>New machine based on an existing one: copies series, features and mechanisms; inherits modules and variables.</summary>
    public Machine Derive(int baseMachineId, string code, string name)
    {
        var baseMachine = Get(baseMachineId) ?? throw new InvalidOperationException("找不到基礎機型。");
        return Save(new Machine
        {
            Code = code,
            Name = name,
            SeriesId = baseMachine.SeriesId,
            BaseMachineId = baseMachine.Id,
            Features = [.. baseMachine.Features],
            Mechanisms = [.. baseMachine.Mechanisms],
        });
    }

    /// <summary>Deletes a machine with its own modules and label entries. Returns an explanation when it cannot.</summary>
    public string? Delete(int machineId)
    {
        using var db = factory.Create();
        if (db.Manuals.Any(m => m.MachineId == machineId))
            return "此機型已有手冊，請先刪除手冊。";
        if (db.Machines.Any(m => m.BaseMachineId == machineId))
            return "有其他機型以此機型為基礎，請先修改那些機型。";
        db.Modules.Where(m => m.Scope == ModuleScope.Machine && m.MachineId == machineId).ExecuteDelete();
        // Machine-scope label entries have no foreign key; without this they would linger invisible forever.
        db.LabelEntries.Where(e => e.Scope == ModuleScope.Machine && e.MachineId == machineId).ExecuteDelete();
        db.Machines.Where(m => m.Id == machineId).ExecuteDelete();
        return null;
    }

    private static bool CreatesCycle(ManualStudioDbContext db, int machineId, int baseId)
    {
        if (machineId == 0)
            return false;
        var parents = db.Machines.AsNoTracking().ToDictionary(m => m.Id, m => m.BaseMachineId);
        int? current = baseId;
        var seen = new HashSet<int>();
        while (current is int id && seen.Add(id))
        {
            if (id == machineId)
                return true;
            current = parents.GetValueOrDefault(id);
        }
        return false;
    }
}
