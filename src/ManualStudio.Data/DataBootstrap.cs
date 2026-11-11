using ManualStudio.Core.Diagnostics;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data;

public static class DataBootstrap
{
    /// <summary>
    /// Creates folders, applies migrations and loads the builtin library into an empty database.
    /// The label library and term base are loaded whenever their tables are empty, so older databases receive them after an upgrade.
    /// </summary>
    /// <returns>True when the seed library was imported.</returns>
    public static bool Initialize(AppPaths paths, DataContextFactory factory, AssetStore assets, string? seedDirectory)
    {
        paths.EnsureCreated();
        bool needsLibrary, partialLibrary, needsLabels, needsTerms;
        var log = AppLog.For("Data");
        using (var db = factory.Create())
        {
            var pending = db.Database.GetPendingMigrations().ToList();
            if (pending.Count > 0)
                log.LogInformation("升级数据库：{Migrations}", string.Join("、", pending));
            db.Database.Migrate();
            RemoveObsoleteSettings(db, log);
            LegacyTitleUpgrade.Run(db, log);
            FollowLatestLibrary(db, log);
            needsLibrary = !db.Modules.Any();
            partialLibrary = needsLibrary && (db.Series.Any() || db.Machines.Any() || db.Templates.Any()
                || db.Manuals.Any() || db.ManualNodes.Any() || db.Snapshots.Any());
            needsLabels = !db.LabelEntries.Any() && !db.LabelPatterns.Any();
            needsTerms = !db.Terms.Any();
        }
        if (seedDirectory is null)
        {
            if (needsLibrary)
                log.LogWarning("数据库是空的，但找不到内建种子数据（data/seed），模块库将是空的");
            return false;
        }
        if (partialLibrary)
            throw new InvalidDataException("模块库为空，但数据库中仍有机型、骨架或手册数据。为避免重复或覆盖现有数据，已停止自动载入内建模块；请先从备份恢复数据库。");

        var importer = new SeedImporter(factory, assets);
        if (needsLibrary)
            importer.Import(seedDirectory);
        if (needsLabels)
            importer.ImportLabels(seedDirectory);
        if (needsTerms)
            importer.ImportTerms(seedDirectory);
        var loaded = new[] { (needsLibrary, "模块库"), (needsLabels, "释义库"), (needsTerms, "术语库") }.Where(x => x.Item1).Select(x => x.Item2).ToList();
        if (loaded.Count > 0)
            log.LogInformation("载入内建数据：{Parts}（来自 {Seed}）", string.Join("、", loaded), seedDirectory);
        return needsLibrary;
    }

    /// <summary>
    /// Translation was removed (the Google Cloud engine first, the free web channel on 2026-11-10), but its settings rows
    /// stay in databases upgraded from an older version. They are dead configuration and one of them held an absolute
    /// service-account path, so they are deleted rather than carried along (and exported in diagnostics packages).
    /// </summary>
    /// <summary>
    /// Since 2026-11-10 a manual always shows the latest version of shared content: maintaining it in the library updates
    /// every manual, and released versions stay in their snapshots. Nodes pinned under the earlier rule are unpinned once.
    /// </summary>
    private static void FollowLatestLibrary(ManualStudioDbContext db, ILogger log)
    {
        var unpinned = db.ManualNodes.Where(n => n.PinnedVersion != null)
            .ExecuteUpdate(s => s.SetProperty(n => n.PinnedVersion, (int?)null));
        if (unpinned > 0)
            log.LogInformation("共用内容改为跟随最新版：解除 {Count} 个手册节点的版本锁定", unpinned);
    }

    private static void RemoveObsoleteSettings(ManualStudioDbContext db, ILogger log)
    {
        var obsolete = db.Settings
            .Where(s => s.Key.StartsWith("google.") || s.Key.StartsWith("translation."))
            .ToList();
        if (obsolete.Count == 0)
            return;
        db.Settings.RemoveRange(obsolete);
        db.SaveChanges();
        log.LogInformation("清理已废弃的翻译设置：{Keys}", string.Join("、", obsolete.Select(s => s.Key)));
    }
}
