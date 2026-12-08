using System.Text.Json;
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
        using var transaction = db.Database.BeginTransaction();
        if (!db.Machines.Any(m => m.Id == machineId))
            return null;
        if (db.Manuals.Any(m => m.MachineId == machineId))
            return "此機型已有手冊，請先刪除手冊。";
        if (db.Machines.Any(m => m.BaseMachineId == machineId))
            return "有其他機型以此機型為基礎，請先修改那些機型。";

        var owned = db.Modules.AsNoTracking()
            .Where(m => m.Scope == ModuleScope.Machine && m.MachineId == machineId).ToList();
        var moduleIds = owned.Select(m => m.Id).ToList();
        if (moduleIds.Count > 0)
        {
            // Existing manuals keep direct module ids even after their machine's base is changed.
            var usingManual = db.ManualNodes.Where(n => n.ModuleId != null && moduleIds.Contains(n.ModuleId.Value))
                .Join(db.Manuals, node => node.ManualId, manual => manual.Id, (_, manual) => manual.Title)
                .FirstOrDefault();
            if (usingManual is not null)
                return $"手册「{usingManual}」仍在使用此机型的专属内容，请先在该手册中改用其他内容或移除引用，再删除机型。";

            var derivedModule = db.Modules.AsNoTracking()
                .FirstOrDefault(m => m.BaseModuleId != null && moduleIds.Contains(m.BaseModuleId.Value) && !moduleIds.Contains(m.Id));
            if (derivedModule is not null)
                return $"模块「{derivedModule.Title}」仍以此机型的内容为来源，删除会丢失版本比较和还原依据，请先处理该模块的来源关系。";

            if (DefaultBindingDependency(db, machineId, moduleIds.ToHashSet()) is { } bindingReason)
                return bindingReason;

            // Skeletons resolve keys, not ids. A remaining module with the same key still supplies that key.
            var keys = owned.Select(m => m.Key).ToHashSet(StringComparer.Ordinal);
            keys.ExceptWith(db.Modules.AsNoTracking().Where(m => !moduleIds.Contains(m.Id)).Select(m => m.Key));
            var template = db.Templates.AsNoTracking().ToList()
                .FirstOrDefault(t => TemplateKeys(t.Nodes).Any(keys.Contains));
            if (template is not null)
                return $"骨架「{template.Name}」仍引用此机型独有的内容，请先调整骨架中的引用，再删除机型。";
        }

        // Released snapshots contain their own resolved text. Keep them and all asset files intact.
        if (moduleIds.Count > 0)
        {
            // Clear internal self-references among modules owned by this machine before deleting under FK enforcement.
            db.Modules.Where(m => moduleIds.Contains(m.Id) && m.BaseModuleId != null)
                .ExecuteUpdate(s => s.SetProperty(m => m.BaseModuleId, (int?)null));
            db.Modules.Where(m => moduleIds.Contains(m.Id)).ExecuteDelete();
        }
        // Clear any legacy stray MachineId on non-Machine modules/labels so FK Restrict does not fail and FK Cascade never deletes shared labels.
        db.Modules.Where(m => m.Scope != ModuleScope.Machine && m.MachineId == machineId)
            .ExecuteUpdate(s => s.SetProperty(m => m.MachineId, (int?)null));
        db.LabelEntries.Where(e => e.Scope != ModuleScope.Machine && e.MachineId == machineId)
            .ExecuteUpdate(s => s.SetProperty(e => e.MachineId, (int?)null));
        // Explicitly remove machine-scoped label entries (also enforced by FK_LabelEntries_Machines_MachineId Cascade).
        db.LabelEntries.Where(e => e.Scope == ModuleScope.Machine && e.MachineId == machineId).ExecuteDelete();
        var settingKeys = moduleIds.Select(id => ManualChapterCatalogService.SettingPrefix + id)
            .Append($"six-chapter.bindings.{machineId}").ToList();
        db.Settings.Where(s => settingKeys.Contains(s.Key)).ExecuteDelete();
        db.Machines.Where(m => m.Id == machineId).ExecuteDelete();
        transaction.Commit();
        return null;
    }

    private static string? DefaultBindingDependency(ManualStudioDbContext db, int machineId, IReadOnlySet<int> moduleIds)
    {
        const string prefix = "six-chapter.bindings.";
        var machines = db.Machines.AsNoTracking().Where(m => m.Id != machineId).ToDictionary(m => m.Id, m => m.Code);
        foreach (var setting in db.Settings.AsNoTracking().Where(s => s.Key.StartsWith(prefix)).ToList())
        {
            if (!int.TryParse(setting.Key[prefix.Length..], out var ownerId) || !machines.TryGetValue(ownerId, out var code))
                continue;
            try
            {
                using var json = JsonDocument.Parse(setting.Value);
                if (json.RootElement.ValueKind != JsonValueKind.Object)
                    throw new JsonException();
                foreach (var property in new[] { "ActionModuleIds", "FaultModuleIds" })
                {
                    if (!json.RootElement.TryGetProperty(property, out var ids)) continue;
                    if (ids.ValueKind != JsonValueKind.Array) throw new JsonException();
                    foreach (var value in ids.EnumerateArray())
                    {
                        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var id))
                            throw new JsonException();
                        if (moduleIds.Contains(id))
                            return $"机型「{code}」的常用章节仍选用了此机型的内容，请先取消这些选择，再删除机型。";
                    }
                }
            }
            catch (JsonException)
            {
                return $"机型「{code}」的常用章节设置无法读取，暂时不能确认内容是否仍被使用；请先修复该设置再删除机型。";
            }
        }
        return null;
    }

    private static IEnumerable<string> TemplateKeys(IEnumerable<TemplateNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Kind == NodeKind.Module && node.ModuleKey is { } key)
                yield return key;
            foreach (var childKey in TemplateKeys(node.Children))
                yield return childKey;
        }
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
