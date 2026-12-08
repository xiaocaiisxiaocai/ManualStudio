using ManualStudio.Core.Model;
using ManualStudio.Core.Text;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Services;

/// <summary>Writes values filled in the document to the record that owns them, in one transaction.</summary>
public sealed class ManualFieldService(DataContextFactory factory)
{
    public void Save(Manual manual, IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0) return;
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        var nextVersion = ManualWriteGuard.Advance(db, manual.Id, manual.UpdatedAt);
        var current = ApplyInContext(db, manual.Id, values);
        db.SaveChanges();
        transaction.Commit();
        SyncAfterCommit(manual, current, nextVersion);
    }

    /// <summary>Writes machine- or company-level field values when editing outside a specific manual (e.g. in the library).</summary>
    public void SaveForMachine(int? machineId, IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0) return;
        using var db = factory.Create();
        using var transaction = db.Database.BeginTransaction();
        ApplyForMachineInContext(db, machineId, values);
        db.SaveChanges();
        transaction.Commit();
    }

    internal static void ApplyForMachineInContext(ManualStudioDbContext db, int? machineId, IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0) return;
        var clean = NormalizeValues(values);
        var machine = machineId is int id
            ? db.Machines.Find(id) ?? throw new InvalidOperationException("机型已被删除。")
            : null;
        ApplyMachineOrGlobal(db, machine, null, clean);
    }

    /// <summary>Routes a copied value map to its owners without saving or changing any caller-owned object.</summary>
    internal static Manual ApplyInContext(ManualStudioDbContext db, int manualId, IReadOnlyDictionary<string, string>? values)
    {
        var current = db.Manuals.Find(manualId) ?? throw new InvalidOperationException("手册已被删除。");
        if (values is null || values.Count == 0) return current;
        var clean = NormalizeValues(values);
        var machine = db.Machines.Find(current.MachineId) ?? throw new InvalidOperationException("机型已被删除。");
        ApplyMachineOrGlobal(db, machine, current, clean);
        return current;
    }

    private static Dictionary<string, string> NormalizeValues(IReadOnlyDictionary<string, string> values)
    {
        var clean = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in values)
        {
            var key = pair.Key.Trim();
            var value = pair.Value.Trim();
            if (key.Length == 0 || value.Length == 0)
                throw new InvalidOperationException("填写的资料名称和值不能为空。");
            if (clean.TryGetValue(key, out var existing) && !string.Equals(existing, value, StringComparison.Ordinal))
                throw new InvalidOperationException($"资料「{key}」存在多个不同的填写值，请统一后再保存。");
            clean[key] = value;
        }
        return clean;
    }

    private static void ApplyMachineOrGlobal(ManualStudioDbContext db, Machine? machine, Manual? current,
        IReadOnlyDictionary<string, string> clean)
    {
        var touchedMachine = false;
        foreach (var (key, value) in clean)
        {
            var source = VariableCatalog.All.FirstOrDefault(definition => definition.Key == key)?.Source
                ?? (db.Settings.Any(setting => setting.Key == SettingKeys.VariablePrefix + key)
                    ? VariableSource.Global : VariableSource.Machine);
            if (source == VariableSource.Machine)
            {
                if (machine is null)
                    throw new InvalidOperationException($"「{key}」属于机型资料，请先新建并选择预览机型后再填写。");
                machine.Variables[key] = value;
                touchedMachine = true;
                continue;
            }
            // A value previously put in the wrong dictionary must not hide the newly corrected owner.
            if (machine is not null && machine.Variables.Remove(key))
                touchedMachine = true;
            if (source == VariableSource.Global)
            {
                var settingKey = SettingKeys.VariablePrefix + key;
                if (db.Settings.Find(settingKey) is { } setting) setting.Value = value;
                else db.Settings.Add(new AppSetting { Key = settingKey, Value = value });
                continue;
            }
            switch (key)
            {
                case VariableCatalog.ManualNo when current is not null: current.ManualNo = value; break;
                case VariableCatalog.ManualVersion when current is not null: current.Version = value; break;
                case VariableCatalog.ManualTitle when current is not null: current.Title = value; break;
                case VariableCatalog.ManualNo or VariableCatalog.ManualVersion or VariableCatalog.ManualTitle:
                    throw new InvalidOperationException($"「{key}」属于具体手册的本册信息，请在制册工作台中修改。");
                case VariableCatalog.MachineName:
                    if (machine is null) throw new InvalidOperationException("请先新建并选择预览机型后再修改设备名称。");
                    machine.Name = value;
                    touchedMachine = true;
                    break;
                case VariableCatalog.Model:
                    if (machine is null) throw new InvalidOperationException("请先新建并选择预览机型后再修改机型代码。");
                    if (db.Machines.Any(other => other.Code == value && other.Id != machine.Id))
                        throw new InvalidOperationException($"機型代碼「{value}」已存在，請使用其他代碼。");
                    machine.Code = value;
                    touchedMachine = true;
                    break;
                case VariableCatalog.Series:
                    if (machine is null) throw new InvalidOperationException("请先新建并选择预览机型后再修改产品系列。");
                    var series = db.Series.FirstOrDefault(item => item.Name == value);
                    if (series is null) { series = new ProductSeries { Name = value }; db.Series.Add(series); }
                    machine.Series = series;
                    touchedMachine = true;
                    break;
                default: throw new InvalidOperationException($"「{key}」由系统计算，不能通过填写资料修改。");
            }
        }
        if (machine is not null && touchedMachine)
            machine.UpdatedAt = DateTime.Now;
    }

    /// <summary>Publish metadata and the write token only after the encompassing transaction has committed.</summary>
    internal static void SyncAfterCommit(Manual manual, Manual current, DateTime nextVersion)
    {
        manual.ManualNo = current.ManualNo;
        manual.Title = current.Title;
        manual.Version = current.Version;
        manual.UpdatedAt = nextVersion;
    }
}
