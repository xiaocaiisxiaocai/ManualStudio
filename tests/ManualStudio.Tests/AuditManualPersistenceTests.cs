using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public sealed class AuditManualPersistenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-manual-persistence-").FullName;
    private readonly DataContextFactory _factory;
    private readonly ManualService _manuals;
    private readonly LibraryService _library;
    private readonly ManualChapterImportService _imports;
    private readonly Machine _machine;

    public AuditManualPersistenceTests()
    {
        var paths = new AppPaths(_root);
        paths.EnsureCreated();
        _factory = new DataContextFactory(paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _manuals = new ManualService(_factory, new SettingsService(_factory), new AssetStore(paths));
        _library = new LibraryService(_factory);
        _imports = new ManualChapterImportService(_factory);
        _machine = new MachineService(_factory).Save(new Machine { Code = "PERSIST-100", Name = "保存测试" });
    }

    [Fact]
    public void A_stale_structure_save_cannot_remove_another_windows_new_section_or_discard_pending_input()
    {
        var manual = NewManual();
        var first = _manuals.Load(manual.Id)!;
        var second = _manuals.Load(manual.Id)!;
        var token = second.UpdatedAt;
        var secondRoot = second.Roots.Single();
        var oldId = secondRoot.Id;
        _manuals.AddNewModule(first, first.Roots.Single(), null, ModuleType.Text, "另一窗口新增", null);
        second.Title = "尚未保存的名称";
        second.ManualNo = "PENDING";
        secondRoot.Title = "尚未保存的章名";

        var error = Assert.Throws<InvalidOperationException>(() => _manuals.SaveStructure(second));

        Assert.Contains("其他窗口", error.Message);
        Assert.Equal(("尚未保存的名称", "PENDING", "尚未保存的章名", oldId, token),
            (second.Title, second.ManualNo, secondRoot.Title, secondRoot.Id, second.UpdatedAt));
        var stored = _manuals.Load(manual.Id)!;
        Assert.Equal("测试手册", stored.Title);
        Assert.Single(stored.Nodes, n => n.Kind == NodeKind.Module);
    }

    [Fact]
    public void A_stale_content_save_is_rejected_before_creating_an_override()
    {
        var source = SharedModule();
        var manual = NewManual(source);
        var first = _manuals.Load(manual.Id)!;
        var stale = _manuals.Load(manual.Id)!;
        var staleNode = stale.Nodes.Single(n => n.ModuleId is not null);
        _manuals.AddNewModule(first, first.Roots.Single(), null, ModuleType.Text, "新的一节", null);

        Assert.Throws<InvalidOperationException>(() => _manuals.SaveNodeContent(stale, staleNode,
            "未保存标题", [new ParagraphBlock { Text = "未保存正文" }], null, null));

        Assert.Equal(source.Id, staleNode.ModuleId);
        using var db = _factory.Create();
        Assert.Equal(2, db.Modules.Count());
        Assert.Equal(2, db.ModuleRevisions.Count());
        Assert.Equal(2, _manuals.Load(manual.Id)!.Nodes.Count(n => n.ModuleId is not null));
    }

    [Fact]
    public void The_write_token_is_monotonic_even_when_the_stored_time_is_ahead_of_the_clock()
    {
        var manual = NewManual();
        var future = DateTime.Now.AddDays(1);
        using (var db = _factory.Create())
            db.Manuals.Where(m => m.Id == manual.Id).ExecuteUpdate(update => update.SetProperty(m => m.UpdatedAt, future));
        manual = _manuals.Load(manual.Id)!;
        _manuals.SaveStructure(manual);
        Assert.True(manual.UpdatedAt > future);
        var first = manual.UpdatedAt;
        _manuals.SaveStructure(manual);
        Assert.True(manual.UpdatedAt > first);
        Assert.Equal(manual.UpdatedAt, _manuals.Load(manual.Id)!.UpdatedAt);
    }

    [Theory]
    [InlineData("content")]
    [InlineData("local")]
    [InlineData("library")]
    [InlineData("latest")]
    [InlineData("revert")]
    public void A_failed_node_write_preserves_the_same_objects_links_and_token_and_can_be_retried(string operation)
    {
        var source = SharedModule();
        var manual = NewManual(source);
        var parent = manual.Roots.Single();
        var node = parent.Children.Single();
        if (operation == "revert")
            _manuals.SaveNodeContent(manual, node, "本机覆盖", [new ParagraphBlock { Text = "覆盖正文" }], null, null);
        if (operation == "latest") node.PinnedVersion = 1;
        manual.Title = "仍保留的输入";
        var list = manual.Nodes;
        var children = parent.Children;
        var expected = manual.Nodes.Select(n => (n.Id, n.ModuleId, n.ParentId, n.Mode, n.PinnedVersion)).ToArray();
        var token = manual.UpdatedAt;
        int modulesBefore;
        using (var db = _factory.Create()) modulesBefore = db.Modules.Count();
        RejectNodes();

        void Save()
        {
            switch (operation)
            {
                case "content": _manuals.SaveNodeContent(manual, node, "修改后的标题", [new ParagraphBlock { Text = "修改后的正文" }], null, null); break;
                case "local": _manuals.ConvertToLocal(manual, node, null); break;
                case "library": _manuals.AddLibraryModule(manual, parent, null, source.Id); break;
                case "latest": _manuals.UpdateToLatest(manual, node); break;
                case "revert": Assert.True(_manuals.RevertToLibrary(manual, node)); break;
            }
        }

        Assert.Throws<DbUpdateException>(Save);

        Assert.Same(list, manual.Nodes);
        Assert.Same(children, parent.Children);
        Assert.Same(node, parent.Children.Single());
        Assert.Same(parent, node.Parent);
        Assert.Equal(expected, manual.Nodes.Select(n => (n.Id, n.ModuleId, n.ParentId, n.Mode, n.PinnedVersion)));
        Assert.Equal(("仍保留的输入", token), (manual.Title, manual.UpdatedAt));
        using (var db = _factory.Create()) Assert.Equal(modulesBefore, db.Modules.Count());
        AllowNodes();
        Save();
        var stored = _manuals.Load(manual.Id)!;
        Assert.Equal("仍保留的输入", stored.Title);
        Assert.Equal(operation == "library" ? 2 : 1, stored.Nodes.Count(n => n.ModuleId is not null));
        Assert.DoesNotContain(_manuals.Render(stored).Issues, i => i.Code == "node.missing-module");
    }

    [Fact]
    public void Failed_addition_leaves_no_ghost_child_and_keeps_pending_structure_edits()
    {
        var manual = NewManual();
        var parent = manual.Roots.Single();
        parent.Title = "尚未保存的章标题";
        var id = parent.Id;
        var token = manual.UpdatedAt;
        RejectNodes();

        Assert.Throws<DbUpdateException>(() => _manuals.AddNewModule(manual, parent, null, ModuleType.Text, "新节", null));

        Assert.Same(parent, Assert.Single(manual.Nodes));
        Assert.Empty(parent.Children);
        Assert.Equal((id, "尚未保存的章标题", token), (parent.Id, parent.Title, manual.UpdatedAt));
        AllowNodes();
        var added = _manuals.AddNewModule(manual, parent, null, ModuleType.Text, "重试新节", null);
        Assert.Same(added, parent.Children.Single());
        var stored = _manuals.Load(manual.Id)!;
        Assert.Equal("尚未保存的章标题", stored.Roots.Single().Title);
        Assert.Single(stored.Roots.Single().Children);
    }

    [Fact]
    public void Chapter_identity_survives_duplicate_names_renaming_reordering_and_repeated_node_rewrites()
    {
        var manual = SixChapter();
        var hmi = manual.Roots.ElementAt(2);
        var parts = manual.Roots.ElementAt(5);
        manual.Roots.ElementAt(1).Title = hmi.Title;
        _manuals.SaveStructure(manual);
        _manuals.SaveStructure(manual);
        hmi.Title = "新的画面章节";
        parts.Title = "新的清单章节";
        ManualTree.Move(manual, hmi, null, 0);
        ManualTree.Move(manual, parts, null, 1);
        _manuals.SaveStructure(manual);

        Assert.Equal(hmi.Id.ToString(), Setting(manual.Id, 3, identity: true));
        Assert.Equal(parts.Id.ToString(), Setting(manual.Id, 6, identity: true));
        UploadScreen(manual.Id);
        var table = new ManualStudio.Import.BomTable("零件", ["料号"], [["001"]]) { SourceName = "parts.xlsx" };
        _imports.ImportWorkbook(manual.Id, [table]);

        var stored = _manuals.Load(manual.Id)!;
        Assert.Contains(stored.Nodes, n => n.ParentId == hmi.Id && n.ModuleId is int id && _library.Get(id)!.Type == ModuleType.Screen);
        Assert.Contains(stored.Nodes, n => n.ParentId == parts.Id && n.ModuleId is int id && _library.Get(id)!.Type == ModuleType.Bom);
    }

    [Fact]
    public void A_unique_legacy_title_is_upgraded_before_it_is_renamed_or_reordered()
    {
        var manual = SixChapter();
        RemoveIdentitySettings(manual.Id);
        var hmi = manual.Roots.ElementAt(2);
        Assert.Equal(hmi.Id, _imports.ResolveTarget(manual.Id, 3));
        Assert.Null(Setting(manual.Id, 3, identity: true));
        hmi.Title = "自订标题";
        ManualTree.Move(manual, hmi, null, 0);

        _manuals.SaveStructure(manual);

        Assert.Equal(hmi.Id.ToString(), Setting(manual.Id, 3, identity: true));
        Assert.Equal("自订标题", Setting(manual.Id, 3));
        UploadScreen(manual.Id);
        Assert.Contains(_manuals.Load(manual.Id)!.Nodes, n => n.ParentId == hmi.Id && n.ModuleId is not null);
    }

    [Fact]
    public void An_ambiguous_legacy_target_does_not_block_saving_or_guess_but_can_be_explicitly_repaired()
    {
        var manual = SixChapter();
        var hmi = manual.Roots.ElementAt(2);
        manual.Roots.ElementAt(1).Title = hmi.Title;
        _manuals.SaveStructure(manual);
        RemoveIdentitySettings(manual.Id);
        _manuals.SaveStructure(manual);

        Assert.Equal("0", Setting(manual.Id, 3, identity: true));
        Assert.Throws<ManualChapterSelectionRequiredException>(() => UploadScreen(manual.Id));
        var token = manual.UpdatedAt;
        _imports.BindChapter(manual, 3, hmi.Id);
        Assert.True(manual.UpdatedAt > token);
        UploadScreen(manual.Id);
        Assert.Contains(_manuals.Load(manual.Id)!.Nodes, n => n.ParentId == hmi.Id && n.ModuleId is not null);
    }

    [Fact]
    public void Removing_the_bound_chapter_does_not_redirect_uploads_to_a_same_named_chapter()
    {
        var manual = SixChapter();
        var hmi = manual.Roots.ElementAt(2);
        var replacement = manual.Roots.ElementAt(1);
        replacement.Title = hmi.Title;
        ManualTree.Remove(manual, hmi);
        _manuals.SaveStructure(manual);

        Assert.Throws<ManualChapterSelectionRequiredException>(() => UploadScreen(manual.Id));
        Assert.Equal("0", Setting(manual.Id, 3, identity: true));
        _imports.BindChapter(manual, 3, replacement.Id);
        UploadScreen(manual.Id);
        Assert.Contains(_manuals.Load(manual.Id)!.Nodes, n => n.ParentId == replacement.Id && n.ModuleId is not null);
    }

    [Fact]
    public void Failed_node_rewrite_keeps_chapter_settings_and_token_consistent_for_the_same_object_retry()
    {
        var manual = SixChapter();
        var hmi = manual.Roots.ElementAt(2);
        var oldId = hmi.Id;
        var oldTitle = Setting(manual.Id, 3);
        var oldToken = manual.UpdatedAt;
        hmi.Title = "未保存的新章名";
        RejectNodes();

        Assert.Throws<DbUpdateException>(() => _manuals.SaveStructure(manual));

        Assert.Equal(oldId, hmi.Id);
        Assert.Equal(oldId.ToString(), Setting(manual.Id, 3, identity: true));
        Assert.Equal(oldTitle, Setting(manual.Id, 3));
        Assert.Equal(oldToken, manual.UpdatedAt);
        Assert.Equal("未保存的新章名", hmi.Title);
        AllowNodes();
        _manuals.SaveStructure(manual);
        Assert.Equal(hmi.Id.ToString(), Setting(manual.Id, 3, identity: true));
        Assert.Equal(hmi.Title, Setting(manual.Id, 3));
    }

    [Fact]
    public void An_upload_invalidates_a_previously_loaded_tree_instead_of_being_erased_by_it()
    {
        var manual = SixChapter();
        UploadScreen(manual.Id);
        manual.ManualNo = "尚未保存的新编号";

        Assert.Throws<InvalidOperationException>(() => _manuals.SaveStructure(manual));

        Assert.Equal("尚未保存的新编号", manual.ManualNo);
        Assert.Contains(_manuals.Load(manual.Id)!.Nodes, n => n.ModuleId is int id && _library.Get(id)!.Type == ModuleType.Screen);
    }

    private Manual NewManual(Module? module = null)
    {
        var manual = new Manual { MachineId = _machine.Id, Title = "测试手册", ManualNo = "P-1" };
        var chapter = ManualTree.AddChapter(manual, null, "正文");
        if (module is not null) ManualTree.AddModule(manual, chapter, module);
        using var db = _factory.Create();
        db.Manuals.Add(manual);
        db.SaveChanges();
        return manual;
    }

    private Manual SixChapter() => new SixChapterManualService(_factory).Create(_machine.Id, "六章测试", "S-1").Manual;

    private Module SharedModule() => _library.Create(new Module
    {
        Key = "action.shared", Title = "共用正文", Blocks = [new ParagraphBlock { Text = "原始正文" }],
    }, null);

    private void UploadScreen(int manualId) => _imports.AddScreens(manualId,
        [("screen.png", "测试画面", new List<ScreenElement> { new() { Label = "启动", Description = "启动设备" } })]);

    private string? Setting(int manualId, int chapter, bool identity = false) =>
        new SettingsService(_factory).Get($"manual.chapter.{manualId}.{chapter}" + (identity ? ".node" : ""));

    private void RemoveIdentitySettings(int manualId)
    {
        using var db = _factory.Create();
        db.Settings.Where(s => s.Key.StartsWith($"manual.chapter.{manualId}.") && s.Key.EndsWith(".node")).ExecuteDelete();
    }

    private void RejectNodes()
    {
        using var db = _factory.Create();
        db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_audit_node BEFORE INSERT ON ManualNodes BEGIN SELECT RAISE(ABORT, 'node write rejected'); END;");
    }

    private void AllowNodes()
    {
        using var db = _factory.Create();
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_audit_node;");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
