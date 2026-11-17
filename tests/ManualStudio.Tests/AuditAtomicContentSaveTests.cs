using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Data.Seed;
using ManualStudio.Import;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public sealed class AuditAtomicContentSaveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-atomic-content-").FullName;
    private readonly DataContextFactory _factory;
    private readonly ManualService _manuals;
    private readonly LibraryService _library;
    private readonly MachineService _machines;
    private readonly SettingsService _settings;
    private readonly Machine _machine;

    public AuditAtomicContentSaveTests()
    {
        var paths = new AppPaths(_root);
        paths.EnsureCreated();
        _factory = new DataContextFactory(paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _settings = new SettingsService(_factory);
        _manuals = new ManualService(_factory, _settings, new AssetStore(paths));
        _library = new LibraryService(_factory);
        _machines = new MachineService(_factory);
        _machine = _machines.Save(new Machine { Code = "ATOMIC-100", Name = "原子保存测试" });
    }

    [Fact]
    public void A_stale_shared_save_is_rejected_before_library_or_field_writes()
    {
        var module = Module();
        var manual = Manual(module);
        var stale = _manuals.Load(manual.Id)!;
        var oldToken = stale.UpdatedAt;
        _manuals.SaveStructure(manual);
        var edited = Edit(module);
        var fields = Fields();

        Assert.Throws<InvalidOperationException>(() => _manuals.SaveSharedContent(stale, edited, "test", fields));

        AssertUnchanged(module, stale, oldToken);
        Assert.Equal(" 待保存编号 ", fields["手冊編號"]);
        Assert.Equal("待保存正文", edited.Blocks.Single().Texts().Single());
        Assert.Equal(1, edited.Version);
    }

    [Fact]
    public void Failed_fields_roll_back_shared_content_metadata_and_other_manual_tokens_and_allow_same_object_retry()
    {
        var module = Module();
        var manual = Manual(module);
        var other = Manual(module);
        var otherToken = other.UpdatedAt;
        var token = manual.UpdatedAt;
        var edited = Edit(module);
        var fields = Fields();
        manual.Title = "未保存的手册名称";
        RejectGlobalField();

        Assert.Throws<DbUpdateException>(() => _manuals.SaveSharedContent(manual, edited, "test", fields));

        AssertUnchanged(module, manual, token);
        Assert.Equal("未保存的手册名称", manual.Title);
        Assert.Equal("原手册", _manuals.Load(manual.Id)!.Title);
        Assert.Equal(otherToken, _manuals.Load(other.Id)!.UpdatedAt);
        Assert.Equal(" 待保存编号 ", fields["手冊編號"]);
        AllowGlobalField();
        _manuals.SaveSharedContent(manual, edited, "test", fields);

        AssertSaved(module.Id, manual);
        Assert.Equal("未保存的手册名称", _manuals.Load(manual.Id)!.Title);
        Assert.True(_manuals.Load(other.Id)!.UpdatedAt > otherToken);
        Assert.Equal(" 待保存编号 ", fields["手冊編號"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Node_content_and_fields_commit_together_or_restore_the_original_node_and_version(bool owned)
    {
        var module = Module(owned);
        var manual = Manual(module);
        var node = manual.Nodes.Single();
        var identity = (node.Id, node.ModuleId, node.Mode);
        var token = manual.UpdatedAt;
        var fields = Fields();
        List<Block> blocks = [new ParagraphBlock { Text = "待保存正文" }];
        RejectGlobalField();

        Assert.Throws<DbUpdateException>(() => _manuals.SaveNodeContent(manual, node, "修改标题", blocks, null, "test", fields));

        AssertUnchanged(module, manual, token);
        Assert.Same(node, Assert.Single(manual.Nodes));
        Assert.Equal(identity, (node.Id, node.ModuleId, node.Mode));
        using (var db = _factory.Create()) Assert.Single(db.Modules);
        Assert.Equal("待保存正文", blocks.Single().Texts().Single());
        AllowGlobalField();
        var saved = _manuals.SaveNodeContent(manual, node, "修改标题", blocks, null, "test", fields);

        AssertSaved(saved.Id, manual);
        Assert.Equal(owned ? module.Id : saved.Id, node.ModuleId);
        if (!owned)
        {
            Assert.NotEqual(module.Id, saved.Id);
            Assert.Equal("原正文", _library.Get(module.Id)!.Blocks.Single().Texts().Single());
        }
        Assert.Equal(" 待保存编号 ", fields["手冊編號"]);
    }

    [Fact]
    public void Editing_shared_content_in_one_manual_invalidates_the_other_manuals_open_editor()
    {
        var module = Module();
        var first = Manual(module);
        var second = Manual(module);
        var originalSecondToken = second.UpdatedAt;
        var secondEdit = Edit(module, "第二本旧编辑器的正文");

        _manuals.SaveSharedContent(first, Edit(module, "第一本保存的正文"), "first");

        Assert.True(_manuals.Load(second.Id)!.UpdatedAt > originalSecondToken);
        Assert.Throws<InvalidOperationException>(() => _manuals.SaveSharedContent(second, secondEdit, "second"));
        Assert.Equal("第一本保存的正文", _library.Get(module.Id)!.Blocks.Single().Texts().Single());
        Assert.Equal(2, _library.Revisions(module.Id).Count);
        // The current editor got its committed token and can save again without a self-conflict.
        _manuals.SaveSharedContent(first, Edit(module, "第一本继续保存"), "first");
        Assert.Equal("第一本继续保存", _library.Get(module.Id)!.Blocks.Single().Texts().Single());
    }

    [Fact]
    public void Library_content_saves_and_rollbacks_invalidate_open_manuals_but_metadata_only_saves_do_not()
    {
        var module = Module();
        var manual = Manual(module);
        var token = manual.UpdatedAt;
        var metadata = _library.Get(module.Id)!;
        metadata.Notes = "只改备注";
        _library.Save(metadata, "test");
        Assert.Equal(token, _manuals.Load(manual.Id)!.UpdatedAt);

        _library.Save(Edit(module, "库内新正文"), "test");
        Assert.Throws<InvalidOperationException>(() => _manuals.SaveSharedContent(manual, Edit(module), "stale"));
        manual = _manuals.Load(manual.Id)!;
        token = manual.UpdatedAt;
        _library.Rollback(module.Id, 1, "test");
        Assert.True(_manuals.Load(manual.Id)!.UpdatedAt > token);
        Assert.Throws<InvalidOperationException>(() => _manuals.SaveStructure(manual));
        Assert.Equal("原正文", _library.Get(module.Id)!.Blocks.Single().Texts().Single());
        Assert.Equal(3, _library.Revisions(module.Id).Count);
    }

    [Theory]
    [InlineData("bom")]
    [InlineData("pack")]
    [InlineData("title-upgrade")]
    public void Other_content_write_paths_also_invalidate_stale_manuals(string operation)
    {
        var module = operation == "bom" ? _library.Create(new Module
        {
            Key = "bom.atomic", Title = "清單", Scope = ModuleScope.Machine, MachineId = _machine.Id,
            Type = ModuleType.Bom, Blocks = [new TableBlock { Header = ["料號", "說明"], Rows = [["1", "舊內容"]] }],
        }, "test") : Module();
        var manual = Manual(module);
        if (operation == "bom")
            new ImportService(_factory, new AssetStore(new AppPaths(_root)), _library).ImportBom(_machine.Id,
                new BomTable("清單", ["料號", "說明"], [new[] { "2", "新內容" }]), module.Key, module.Title, "test");
        else if (operation == "pack")
        {
            var sourcePaths = new AppPaths(Path.Combine(_root, "source"));
            sourcePaths.EnsureCreated();
            var sourceFactory = new DataContextFactory(sourcePaths);
            using (var db = sourceFactory.Create()) db.Database.Migrate();
            new LibraryService(sourceFactory).Create(new Module
            {
                Key = module.Key, Title = module.Title, Scope = ModuleScope.Builtin,
                Blocks = [new ParagraphBlock { Text = "由包更新的內容" }],
            }, "test");
            var zip = Path.Combine(_root, "library.zip");
            new LibraryPackService(sourceFactory, new AssetStore(sourcePaths), "test").Export(zip, "test");
            new LibraryPackService(_factory, new AssetStore(new AppPaths(_root)), "test").Import(zip, "test");
        }
        else
        {
            using var db = _factory.Create();
            Assert.True(LegacyTitleUpgrade.Run(db, NullLogger.Instance) > 0);
            var token = _manuals.Load(manual.Id)!.UpdatedAt;
            Assert.Equal(0, LegacyTitleUpgrade.Run(db, NullLogger.Instance));
            Assert.Equal(token, _manuals.Load(manual.Id)!.UpdatedAt);
        }
        Assert.Throws<InvalidOperationException>(() => _manuals.SaveStructure(manual));
        Assert.True(_manuals.Load(manual.Id)!.UpdatedAt > manual.UpdatedAt);
    }

    private void AssertUnchanged(Module module, Manual manual, DateTime token)
    {
        var stored = _library.Get(module.Id)!;
        Assert.Equal(1, stored.Version);
        Assert.Equal("原正文", stored.Blocks.Single().Texts().Single());
        Assert.Single(_library.Revisions(module.Id));
        Assert.Equal(token, manual.UpdatedAt);
        Assert.Equal("OLD-1", manual.ManualNo);
        Assert.Equal("OLD-1", _manuals.Load(manual.Id)!.ManualNo);
        Assert.Null(_settings.Get("var.公司郵箱"));
        Assert.DoesNotContain("電源", _machines.Get(_machine.Id)!.Variables.Keys);
    }

    private void AssertSaved(int moduleId, Manual manual)
    {
        Assert.Equal("待保存正文", _library.Get(moduleId)!.Blocks.Single().Texts().Single());
        Assert.Equal("待保存编号", manual.ManualNo);
        Assert.Equal("待保存编号", _manuals.Load(manual.Id)!.ManualNo);
        Assert.Equal(manual.UpdatedAt, _manuals.Load(manual.Id)!.UpdatedAt);
        Assert.Equal("atomic@example.invalid", _settings.Get("var.公司郵箱"));
        Assert.Equal("380V", _machines.Get(_machine.Id)!.Variables["電源"]);
        Assert.DoesNotContain("手冊編號", _machines.Get(_machine.Id)!.Variables.Keys);
    }

    private static Dictionary<string, string> Fields() => new()
    {
        ["手冊編號"] = " 待保存编号 ", ["公司郵箱"] = "atomic@example.invalid", ["電源"] = "380V",
    };

    private Module Edit(Module source, string text = "待保存正文")
    {
        var edited = _library.Get(source.Id)!;
        edited.Blocks = [new ParagraphBlock { Text = text }];
        return edited;
    }

    private Module Module(bool owned = false) => _library.Create(new Module
    {
        Key = "action.atomic", Title = "原标题", Scope = owned ? ModuleScope.Machine : ModuleScope.Builtin,
        MachineId = owned ? _machine.Id : null, Blocks = [new ParagraphBlock { Text = "原正文" }],
    }, "test");

    private Manual Manual(Module module)
    {
        var manual = new Manual { MachineId = _machine.Id, Title = "原手册", ManualNo = "OLD-1" };
        ManualTree.AddModule(manual, null, module);
        using var db = _factory.Create();
        db.Manuals.Add(manual);
        db.SaveChanges();
        return manual;
    }

    private void RejectGlobalField()
    {
        using var db = _factory.Create();
        db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_atomic_field BEFORE INSERT ON Settings WHEN NEW.Key='var.公司郵箱' BEGIN SELECT RAISE(ABORT, 'field write rejected'); END;");
    }

    private void AllowGlobalField()
    {
        using var db = _factory.Create();
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_atomic_field;");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
