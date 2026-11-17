using DocumentFormat.OpenXml.Packaging;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Json;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Export;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public sealed class ManualIntegrityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-integrity-").FullName;
    private readonly DataContextFactory _factory;
    private readonly ManualService _manuals;
    private readonly LibraryService _library;
    private readonly Machine _machine;

    public ManualIntegrityTests()
    {
        var paths = new AppPaths(_root);
        paths.EnsureCreated();
        _factory = new DataContextFactory(paths);
        using (var db = _factory.Create())
            db.Database.Migrate();
        _manuals = new ManualService(_factory, new SettingsService(_factory), new AssetStore(paths));
        _library = new LibraryService(_factory);
        _machine = new MachineService(_factory).Save(new Machine { Code = "M-1", Name = "Machine" });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private Manual NewManual(Module? module = null)
    {
        var manual = new Manual { MachineId = _machine.Id, ManualNo = "TEST-1", Title = "Manual" };
        if (module is not null)
            ManualTree.AddModule(manual, null, module);
        using var db = _factory.Create();
        db.Manuals.Add(manual);
        db.SaveChanges();
        return manual;
    }

    [Fact]
    public void Released_manual_survives_database_snapshot_and_word_reexport()
    {
        var module = _library.Create(new Module
        {
            Key = "screen", Title = "Screen", Type = ModuleType.Screen,
            Blocks = [new ScreenBlock { Elements = [new ScreenElement { Label = "啟動", Description = "按此鍵啟動設備。" }] }],
        }, null);
        var manual = NewManual(module);
        var rendered = new ManualRenderer(new MemorySource(module)).Render(manual, new MachineLineage([_machine])).Manual;
        _manuals.CreateSnapshot(manual, rendered, "正式版 zh-TW");
        var restored = ManualService.ReadSnapshot(Assert.Single(_manuals.Releases(manual.Id)));
        var screen = Assert.IsType<ScreenBlock>(Assert.Single(restored.Sections).Blocks.Single());
        Assert.Equal("按此鍵啟動設備。", Assert.Single(screen.Elements).Description);

        var path = Path.Combine(_root, "release.docx");
        DocxExporter.Export(restored, path, new ExportOptions());
        using var document = WordprocessingDocument.Open(path, false);
        Assert.Contains("按此鍵啟動設備。", document.MainDocumentPart!.Document!.Body!.InnerText);
    }

    /// <summary>Snapshots written while translation existed carry <c>screenLabels</c>; they still read, the field is ignored.</summary>
    [Fact]
    public void Snapshots_from_the_translation_era_remain_readable()
    {
        const string json = """
            {"language":"th","title":"Old manual","sections":[{"blocks":[{"type":"screen","elements":[{"label":"啟動"}]}]}],
             "snapshotFormat":2,"screenLabels":[{"nodeId":1,"blockId":"00000000-0000-0000-0000-000000000000","elementId":"00000000-0000-0000-0000-000000000000","text":"เริ่มต้น"}]}
            """;
        var restored = ManualService.ReadSnapshot(new ManualSnapshot { Content = json });
        Assert.Equal("Old manual", restored.Title);
        Assert.Equal("啟動", Assert.IsType<ScreenBlock>(restored.Sections[0].Blocks[0]).Elements[0].Label);
    }

    [Fact]
    public void A_failed_language_snapshot_rolls_back_the_entire_release()
    {
        var manual = NewManual();
        using (var db = _factory.Create())
            db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_snapshot BEFORE INSERT ON Snapshots WHEN NEW.Note = 'reject' BEGIN SELECT RAISE(ABORT, 'snapshot failed'); END;");
        Assert.Throws<DbUpdateException>(() => _manuals.CreateSnapshots(manual,
            [(new RenderedManual { Language = "en" }, "正式版 en"), (new RenderedManual { Language = "th" }, "reject")]));
        Assert.Empty(_manuals.Snapshots(manual.Id));
    }

    [Fact]
    public void Converting_a_shared_machine_override_to_local_detaches_only_this_node()
    {
        var builtin = _library.Create(new Module { Key = "shared", Title = "Shared", Blocks = [new ParagraphBlock { Text = "Source" }] }, null);
        var shared = _library.Create(new Module
        {
            Key = "shared", Title = "Override", Scope = ModuleScope.Machine, MachineId = _machine.Id,
            BaseModuleId = builtin.Id, BaseVersion = 1, Blocks = [new ParagraphBlock { Text = "Original override" }],
        }, null);
        var first = NewManual(shared);
        var second = NewManual(shared);
        var node = first.Nodes.Single();
        var local = _manuals.ConvertToLocal(first, node, null);
        Assert.NotEqual(shared.Id, local.Id);
        Assert.NotEqual(shared.Key, local.Key);
        Assert.Null(local.BaseModuleId);
        Assert.Equal(builtin.Id, _library.Get(shared.Id)!.BaseModuleId);
        Assert.Equal(shared.Id, _manuals.Load(second.Id)!.Nodes.Single().ModuleId);
        _manuals.SaveNodeContent(first, node, "Changed locally", [new ParagraphBlock { Text = "Only here" }], null, null);
        Assert.Equal("Original override", ((ParagraphBlock)_library.Get(shared.Id)!.Blocks[0]).Text);
        Assert.Equal("Changed locally", _manuals.LoadNodeContent(_manuals.Load(first.Id)!.Nodes.Single())!.Title);
    }

    [Fact]
    public void New_module_is_rolled_back_when_saving_its_manual_node_fails()
    {
        var manual = NewManual();
        using (var db = _factory.Create())
            db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_node BEFORE INSERT ON ManualNodes BEGIN SELECT RAISE(ABORT, 'node write failed'); END;");
        Assert.Throws<DbUpdateException>(() => _manuals.AddNewModule(manual, null, null, ModuleType.Text, "New", null));
        Assert.Empty(manual.Nodes);
        using (var check = _factory.Create())
        {
            Assert.Empty(check.Modules);
            Assert.Empty(check.ModuleRevisions);
            Assert.Empty(check.ManualNodes);
            check.Database.ExecuteSqlRaw("DROP TRIGGER reject_node;");
        }
        _manuals.AddNewModule(manual, null, null, ModuleType.Text, "Retry", null);
        Assert.Single(manual.Nodes);
        Assert.Single(_manuals.Load(manual.Id)!.Nodes);
    }

    [Fact]
    public void Every_heading_reports_missing_variables_and_pending_content()
    {
        var module = new Module { Id = 1, Key = "text", Title = "【待確認】模組 {模組缺值}", Blocks = [new ParagraphBlock { Text = "完整正文" }] };
        var manual = new Manual { Title = "【待確認】手冊 {手冊缺值}", ManualNo = "X" };
        var chapter = ManualTree.AddChapter(manual, null, "【待確認】章節 {章節缺值}");
        chapter.Id = 10;
        var node = ManualTree.AddModule(manual, chapter, module);
        node.Id = 11;
        var result = new ManualRenderer(new MemorySource(module)).Render(manual, new MachineLineage([_machine]));
        Assert.Equal(3, result.Issues.Count(issue => issue.Code == "variable.missing"));
        Assert.Equal(3, result.Issues.Count(issue => issue.Code == "content.pending"));
        Assert.All(result.Issues.Where(issue => issue.Code is "variable.missing" or "content.pending"),
            issue => Assert.True(ReleaseRules.Blocks(issue)));
    }

    private sealed class MemorySource(params Module[] modules) : IModuleSource
    {
        public Module? GetModule(int id) => modules.FirstOrDefault(module => module.Id == id);
        public ModuleRevision? GetRevision(int moduleId, int version) => null;
        public IReadOnlyList<Module> FindByKey(string key) => modules.Where(module => module.Key == key).ToList();
        public IReadOnlyList<Module> FindByType(ModuleType type) => modules.Where(module => module.Type == type).ToList();
    }
}
