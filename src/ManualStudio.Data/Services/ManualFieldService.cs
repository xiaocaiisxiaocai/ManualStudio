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

    /// <summary>Routes a copied value map to its owners without saving or changing any caller-owned object.</summary>
    internal static Manual ApplyInContext(ManualStudioDbContext db, int manualId, IReadOnlyDictionary<string, string>? values)
    {
        var current = db.Manuals.Find(manualId) ?? throw new InvalidOperationException("手册已被删除。");
        if (values is null || values.Count == 0) return current;
        var clean = values.ToDictionary(pair => pair.Key.Trim(), pair => pair.Value.Trim(), StringComparer.Ordinal);
        if (clean.Any(pair => pair.Key.Length == 0 || pair.Value.Length == 0))
            throw new InvalidOperationException("填写的资料名称和值不能为空。");
        var machine = db.Machines.Find(current.MachineId) ?? throw new InvalidOperationException("机型已被删除。");
        foreach (var (key, value) in clean)
        {
            var source = VariableCatalog.All.FirstOrDefault(definition => definition.Key == key)?.Source
                ?? (db.Settings.Any(setting => setting.Key == SettingKeys.VariablePrefix + key)
                    ? VariableSource.Global : VariableSource.Machine);
            if (source == VariableSource.Machine)
            {
                machine.Variables[key] = value;
                continue;
            }
            // A value previously put in the wrong dictionary must not hide the newly corrected owner.
            machine.Variables.Remove(key);
            if (source == VariableSource.Global)
            {
                var settingKey = SettingKeys.VariablePrefix + key;
                if (db.Settings.Find(settingKey) is { } setting) setting.Value = value;
                else db.Settings.Add(new AppSetting { Key = settingKey, Value = value });
                continue;
            }
            switch (key)
            {
                case VariableCatalog.ManualNo: current.ManualNo = value; break;
                case VariableCatalog.ManualVersion: current.Version = value; break;
                case VariableCatalog.ManualTitle: current.Title = value; break;
                case VariableCatalog.MachineName: machine.Name = value; break;
                case VariableCatalog.Model: machine.Code = value; break;
                case VariableCatalog.Series:
                    var series = db.Series.FirstOrDefault(item => item.Name == value);
                    if (series is null) { series = new ProductSeries { Name = value }; db.Series.Add(series); }
                    machine.Series = series;
                    break;
                default: throw new InvalidOperationException($"「{key}」由系统计算，不能通过填写资料修改。");
            }
        }
        machine.UpdatedAt = DateTime.Now;
        return current;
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
