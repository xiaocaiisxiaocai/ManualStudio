using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Review;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

/// <summary>
/// Manuals are Traditional Chinese only (decided 2026-11-10). Old manuals mix Simplified boilerplate with Traditional
/// machine text; one click converts the prose, while HMI labels and parts lists stay exactly as printed.
/// </summary>
public sealed class TraditionalConversionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-traditional-").FullName;
    private readonly DataContextFactory _factory;
    private readonly ManualService _manuals;
    private readonly LibraryService _library;
    private readonly Machine _machine;

    public TraditionalConversionTests()
    {
        var paths = new AppPaths(_root);
        paths.EnsureCreated();
        _factory = new DataContextFactory(paths);
        using (var db = _factory.Create())
            db.Database.Migrate();
        _manuals = new ManualService(_factory, new SettingsService(_factory), new AssetStore(paths));
        _library = new LibraryService(_factory);
        _machine = new MachineService(_factory).Save(new Machine { Code = "TC-1", Name = "轉換機" });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Converting_a_manual_changes_prose_but_keeps_hmi_labels_parts_and_placeholders()
    {
        var safety = _library.Create(new Module
        {
            Key = "safety.basic", Title = "基本安全知识", Scope = ModuleScope.Builtin,
            Blocks = [new ParagraphBlock { Text = "设备必须按照有关安全操作规则操作，型号 {型號}。" }],
        }, null);
        var screen = _library.Create(new Module
        {
            Key = "hmi.auto", Title = "自动画面", Type = ModuleType.Screen, Scope = ModuleScope.Machine, MachineId = _machine.Id,
            Blocks = [new ScreenBlock { Elements = [new ScreenElement { Label = "启动", Description = "按此键启动设备。" }] }],
        }, null);
        var parts = _library.Create(new Module
        {
            Key = "bom.parts", Title = "耗材清单", Type = ModuleType.Bom, Scope = ModuleScope.Machine, MachineId = _machine.Id,
            Blocks = [new TableBlock { Header = ["料号", "品名"], Rows = [["A-1", "气缸"]] }],
        }, null);
        var manual = new Manual { MachineId = _machine.Id, ManualNo = "TC", Title = "转换机操作说明书" };
        var chapter = ManualTree.AddChapter(manual, null, "安全与预防");
        ManualTree.AddModule(manual, chapter, safety);
        ManualTree.AddModule(manual, null, screen);
        ManualTree.AddModule(manual, null, parts);
        using (var db = _factory.Create())
        {
            db.Manuals.Add(manual);
            db.SaveChanges();
        }
        Assert.Contains(_manuals.Render(manual).Issues, issue => issue.Code == "review.simplified");

        var changed = _manuals.ConvertToTraditional(manual, "tester");

        Assert.Equal(3, changed);
        var reloaded = _manuals.Load(manual.Id)!;
        Assert.Equal("轉換機操作說明書", reloaded.Title);
        Assert.Equal("安全與預防", reloaded.Roots.First().Title);
        var safetyNow = _library.Get(safety.Id)!;
        Assert.Equal("基本安全知識", safetyNow.Title);
        Assert.Equal("設備必須按照有關安全操作規則操作，型號 {型號}。", ((ParagraphBlock)safetyNow.Blocks[0]).Text);
        var element = ((ScreenBlock)_library.Get(screen.Id)!.Blocks[0]).Elements[0];
        Assert.Equal("启动", element.Label);
        Assert.Equal("按此鍵啟動設備。", element.Description);
        var table = (TableBlock)_library.Get(parts.Id)!.Blocks[0];
        Assert.Equal("气缸", table.Rows[0][1]);
        Assert.Equal("耗材清單", _library.Get(parts.Id)!.Title);

        // An HMI label printed in Simplified is not a leftover to fix.
        Assert.DoesNotContain(_manuals.Render(reloaded).Issues, issue => issue.Code == "review.simplified");
    }
}
