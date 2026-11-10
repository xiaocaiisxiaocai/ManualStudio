using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

/// <summary>Manuals created with the old Simplified six-chapter titles are corrected on the next start.</summary>
public sealed class LegacyTitleUpgradeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-legacy-titles-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly AssetStore _assets;

    public LegacyTitleUpgradeTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        _assets = new AssetStore(_paths);
        DataBootstrap.Initialize(_paths, _factory, _assets, SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory));
    }

    [Fact]
    public void Generated_simplified_titles_become_traditional_and_user_titles_stay()
    {
        int machineId;
        using (var db = _factory.Create())
            machineId = db.Machines.AsNoTracking().First().Id;
        var manual = new SixChapterManualService(_factory).Create(machineId, "测试设备 {型號} 操作说明书", "T-1").Manual;

        // Put the database back into the state an older version left behind: these are the titles it used to write.
        string[] legacy = ["安全与预防", "动作概述", "人机接口操作说明", "故障讯息及排除方法", "维护与保养", "耗材与清单"];
        using (var db = _factory.Create())
        {
            var roots = db.ManualNodes.Where(n => n.ManualId == manual.Id && n.ParentId == null).OrderBy(n => n.SortOrder).ToList();
            for (var i = 0; i < roots.Count; i++)
                roots[i].Title = legacy[i];
            roots[5].Title = "自訂的「设定」章"; // already Traditional, with HMI text in quotes: must not be touched
            db.Settings.Single(s => s.Key == $"manual.chapter.{manual.Id}.3").Value = legacy[2];
            db.SaveChanges();
        }

        DataBootstrap.Initialize(_paths, _factory, _assets, SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory));

        using (var db = _factory.Create())
        {
            var titles = db.ManualNodes.Where(n => n.ManualId == manual.Id && n.ParentId == null)
                .OrderBy(n => n.SortOrder).Select(n => n.Title).ToList();
            // OpenCC's conversion gives exactly the titles new manuals are created with.
            Assert.Equal(SixChapterManualService.ChapterTitles.Take(5).Append("自訂的「设定」章"), titles);
            Assert.Equal("人機介面操作說明", db.Settings.Single(s => s.Key == $"manual.chapter.{manual.Id}.3").Value);
            // The placeholder keeps its spelling; the words around it are converted.
            Assert.Equal("測試設備 {型號} 操作說明書", db.Manuals.Single(m => m.Id == manual.Id).Title);
        }

        // A second start finds nothing left to change.
        using (var db = _factory.Create())
            Assert.Equal(0, LegacyTitleUpgrade.Run(db, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
