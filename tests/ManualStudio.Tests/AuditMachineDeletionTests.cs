using System.Text.Json;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public sealed class AuditMachineDeletionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-delete-machine-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly MachineService _machines;
    private readonly LibraryService _library;
    private readonly ManualService _manuals;
    private readonly Machine _source;

    public AuditMachineDeletionTests()
    {
        _paths = new AppPaths(_root);
        _paths.EnsureCreated();
        _factory = new DataContextFactory(_paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _machines = new MachineService(_factory);
        _library = new LibraryService(_factory);
        _manuals = new ManualService(_factory, new SettingsService(_factory), new AssetStore(_paths));
        _source = _machines.Save(new Machine { Code = "BASE-100", Name = "基础机型" });
    }

    [Fact]
    public void Detaching_a_base_does_not_allow_deleting_content_still_used_by_another_manual()
    {
        var module = SourceModule();
        var derived = _machines.Derive(_source.Id, "DERIVED-100", "派生机型");
        var manual = ManualUsing(derived.Id, module);
        derived.BaseMachineId = null;
        _machines.Save(derived);

        var reason = _machines.Delete(_source.Id);

        Assert.Contains(manual.Title, reason);
        Assert.NotNull(_machines.Get(_source.Id));
        Assert.Equal(module.Id, _manuals.Load(manual.Id)!.Nodes.Single().ModuleId);
        Assert.Single(_library.Revisions(module.Id));
        Assert.DoesNotContain(_manuals.Render(_manuals.Load(manual.Id)!).Issues, issue => issue.Code == "node.missing-module");
    }

    [Fact]
    public void An_override_in_the_library_keeps_its_source_module_and_revision()
    {
        var module = SourceModule();
        var other = _machines.Save(new Machine { Code = "OTHER-100", Name = "另一机型" });
        var copy = _library.Create(new Module
        {
            Key = module.Key, Title = "保留来源的专用说明", Scope = ModuleScope.Machine, MachineId = other.Id,
            BaseModuleId = module.Id, BaseVersion = module.Version, Blocks = module.CloneBlocks(),
        }, "test");

        var reason = _machines.Delete(_source.Id);

        Assert.Contains(copy.Title, reason);
        Assert.Equal(module.Id, _library.Get(copy.Id)!.BaseModuleId);
        Assert.Single(_library.Revisions(module.Id));
    }

    [Fact]
    public void Another_machines_default_binding_is_protected_after_its_base_is_removed()
    {
        var module = SourceModule();
        var derived = _machines.Derive(_source.Id, "DEFAULT-100", "常用章节机型");
        var six = new SixChapterManualService(_factory);
        six.SetBindings(derived.Id, [module.Id], []);
        derived.BaseMachineId = null;
        _machines.Save(derived);

        var reason = _machines.Delete(_source.Id);

        Assert.Contains("常用章节", reason);
        Assert.Contains(derived.Code, reason);
        Assert.Equal([module.Id], six.GetBindings(derived.Id).ActionModuleIds);
        Assert.NotNull(_library.Get(module.Id));
    }

    [Fact]
    public void A_nested_skeleton_reference_cannot_lose_its_only_module()
    {
        var module = SourceModule();
        using (var db = _factory.Create())
        {
            db.Templates.Add(new ManualTemplate
            {
                Name = "需要保留的骨架",
                Nodes = [new TemplateNode { Kind = NodeKind.Chapter, Title = "动作", Children =
                    [new TemplateNode { Kind = NodeKind.Module, ModuleKey = module.Key }] }],
            });
            db.SaveChanges();
        }

        Assert.Contains("需要保留的骨架", _machines.Delete(_source.Id));
        Assert.NotNull(_library.Get(module.Id));
    }

    [Fact]
    public void A_remaining_builtin_module_can_supply_the_skeleton_key()
    {
        var module = SourceModule();
        var builtin = _library.Create(new Module
        {
            Key = module.Key, Title = "共用动作", Scope = ModuleScope.Builtin,
            Blocks = [new ParagraphBlock { Text = "共用正文" }],
        }, "test");
        using (var db = _factory.Create())
        {
            db.Templates.Add(new ManualTemplate
            {
                Name = "可继续使用的骨架", Nodes = [new TemplateNode { Kind = NodeKind.Module, ModuleKey = module.Key }],
            });
            db.SaveChanges();
        }

        Assert.Null(_machines.Delete(_source.Id));
        Assert.NotNull(_library.Get(builtin.Id));
        var other = _machines.Save(new Machine { Code = "AFTER-100", Name = "新机型" });
        var built = _manuals.Create(other.Id, _manuals.Templates().Single().Id, "新手册", "NEW-1");
        Assert.Empty(built.Warnings);
        Assert.Equal(builtin.Id, built.Manual.Nodes.Single().ModuleId);
    }

    [Fact]
    public void Deletion_keeps_released_snapshot_content_and_its_picture_after_the_live_reference_is_removed()
    {
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAC0lEQVR42mNgQAcAAAkAAX8vBzIAAAAASUVORK5CYII=");
        var asset = new AssetStore(_paths).ImportBytes(image, ".png");
        var module = SourceModule([new ParagraphBlock { Text = "已发行正文" }, new ImageBlock { Asset = asset }]);
        var other = _machines.Save(new Machine { Code = "RELEASE-100", Name = "发行机型" });
        var manual = ManualUsing(other.Id, module);
        var snapshot = _manuals.CreateSnapshot(manual, _manuals.Render(manual).Manual, ReleaseRules.FormalNotePrefix);
        ManualTree.Remove(manual, manual.Nodes.Single());
        _manuals.SaveStructure(manual);

        Assert.Null(_machines.Delete(_source.Id));

        var kept = Assert.Single(_manuals.Releases(manual.Id));
        Assert.Equal(snapshot.Content, kept.Content);
        var restored = ManualService.ReadSnapshot(kept);
        Assert.Equal("已发行正文", restored.Sections.Single().Blocks.OfType<ParagraphBlock>().Single().Text);
        Assert.Equal(asset, restored.Sections.Single().Blocks.OfType<ImageBlock>().Single().Asset);
        Assert.Equal(image, File.ReadAllBytes(new AssetStore(_paths).GetPath(asset)));
        Assert.NotNull(_manuals.Load(manual.Id));
    }

    [Fact]
    public void A_failure_at_the_last_delete_rolls_back_modules_revisions_labels_settings_and_machine()
    {
        var module = SourceModule();
        new ManualChapterCatalogService(_factory).SetChapter(module.Id, ManualChapter.Action);
        new SixChapterManualService(_factory).SetBindings(_source.Id, [module.Id], []);
        using (var db = _factory.Create())
        {
            db.LabelEntries.Add(new LabelEntry { Label = "启动", Description = "启动车台", Scope = ModuleScope.Machine, MachineId = _source.Id });
            db.SaveChanges();
            db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_machine_delete BEFORE DELETE ON Machines BEGIN SELECT RAISE(ABORT, 'delete rejected'); END;");
        }

        Assert.Throws<SqliteException>(() => _machines.Delete(_source.Id));

        using (var db = _factory.Create())
        {
            Assert.True(db.Machines.Any(m => m.Id == _source.Id));
            Assert.True(db.Modules.Any(m => m.Id == module.Id));
            Assert.Single(db.ModuleRevisions.Where(r => r.ModuleId == module.Id));
            Assert.Single(db.LabelEntries.Where(e => e.MachineId == _source.Id));
            Assert.True(db.Settings.Any(s => s.Key == $"six-chapter.bindings.{_source.Id}"));
            Assert.True(db.Settings.Any(s => s.Key == $"module.chapter.{module.Id}"));
            db.Database.ExecuteSqlRaw("DROP TRIGGER reject_machine_delete;");
        }
        Assert.Null(_machines.Delete(_source.Id));
        using var check = _factory.Create();
        Assert.Empty(check.Machines);
        Assert.Empty(check.Modules);
        Assert.Empty(check.ModuleRevisions);
        Assert.Empty(check.LabelEntries);
        Assert.Empty(check.Settings);
    }

    [Fact]
    public void Unreadable_defaults_of_another_existing_machine_do_not_bypass_dependency_checks()
    {
        var module = SourceModule();
        var other = _machines.Save(new Machine { Code = "BROKEN-100", Name = "设置损坏的机型" });
        new SettingsService(_factory).Set($"six-chapter.bindings.{other.Id}", JsonSerializer.Serialize(new { ActionModuleIds = "invalid" }));

        Assert.Contains("设置无法读取", _machines.Delete(_source.Id));
        Assert.NotNull(_library.Get(module.Id));
    }

    private Module SourceModule(List<Block>? blocks = null) => _library.Create(new Module
    {
        Key = "action.base-owned", Title = "基础机型动作", Type = ModuleType.Text,
        Scope = ModuleScope.Machine, MachineId = _source.Id,
        Blocks = blocks ?? [new ParagraphBlock { Text = "基础动作正文" }],
    }, "test");

    private Manual ManualUsing(int machineId, Module module)
    {
        var manual = new Manual { MachineId = machineId, Title = "其他机型的手册", ManualNo = "TEST-1" };
        ManualTree.AddModule(manual, null, module);
        using var db = _factory.Create();
        db.Manuals.Add(manual);
        db.SaveChanges();
        return manual;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
