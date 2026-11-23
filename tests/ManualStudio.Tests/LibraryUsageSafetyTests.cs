using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public sealed class LibraryUsageSafetyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-library-safety-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly LibraryService _library;
    private readonly SixChapterManualService _six;
    private readonly Machine _first;
    private readonly Machine _second;

    public LibraryUsageSafetyTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        using (var db = _factory.Create())
        {
            db.Database.Migrate();
            _first = new Machine { Code = "SAFE-01", Name = "第一机型" };
            _second = new Machine { Code = "SAFE-02", Name = "第二机型" };
            db.Machines.AddRange(_first, _second);
            db.SaveChanges();
        }
        _library = new LibraryService(_factory);
        _six = new SixChapterManualService(_factory);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Bound_scope_change_is_rejected_without_changing_the_stored_module_or_version()
    {
        var action = Store("action.shared", "共享动作");
        _six.SetBindings(_first.Id, actionModuleIds: [action.Id]);
        var edited = _library.Get(action.Id)!;
        edited.Title = "不应保存的标题";
        edited.Scope = ModuleScope.Machine;
        edited.MachineId = _second.Id;

        Assert.Throws<InvalidOperationException>(() => _library.Save(edited, "tester"));

        var stored = _library.Get(action.Id)!;
        Assert.Equal(("共享动作", ModuleScope.Builtin, (int?)null, 1),
            (stored.Title, stored.Scope, stored.MachineId, stored.Version));
        Assert.Single(_library.Revisions(action.Id));
    }

    [Fact]
    public void Removing_the_binding_allows_the_module_to_become_private_to_another_machine()
    {
        var action = Store("action.private-after-unbind", "可解除动作");
        _six.SetBindings(_first.Id, actionModuleIds: [action.Id]);
        _six.SetBindings(_first.Id, actionModuleIds: []);
        var edited = _library.Get(action.Id)!;
        edited.Scope = ModuleScope.Machine;
        edited.MachineId = _second.Id;

        _library.Save(edited, "tester");

        var stored = _library.Get(action.Id)!;
        Assert.Equal((ModuleScope.Machine, (int?)_second.Id), (stored.Scope, stored.MachineId));
        Assert.Empty(_six.GetBindings(_first.Id).ActionModuleIds);
    }

    [Fact]
    public void A_module_bound_by_either_machine_cannot_be_deleted_until_every_binding_is_removed()
    {
        var fault = Store("fault.shared-delete", "共享故障", ModuleType.FaultTable);
        _six.SetBindings(_first.Id, faultModuleIds: [fault.Id]);
        _six.SetBindings(_second.Id, faultModuleIds: [fault.Id]);

        Assert.NotNull(_library.Delete(fault.Id));
        Assert.NotNull(_library.Get(fault.Id));

        _six.SetBindings(_first.Id, faultModuleIds: []);
        Assert.NotNull(_library.Delete(fault.Id));
        Assert.NotNull(_library.Get(fault.Id));

        _six.SetBindings(_second.Id, faultModuleIds: []);
        Assert.Null(_library.Delete(fault.Id));
        Assert.Null(_library.Get(fault.Id));
    }

    // Listed explicitly: deriving the cases from SixChapterDefaults would let a key dropped from that list go untested.
    [Theory]
    [InlineData("safety.basic")]
    [InlineData("safety.system")]
    [InlineData("safety.touchscreen")]
    [InlineData("spec.basic")]
    [InlineData("maintenance.general")]
    public void Fixed_builtin_defaults_cannot_be_deleted_or_moved_out_of_builtin_scope(string key)
    {
        var type = SixChapterDefaults.MaintenanceKeys.Contains(key) ? ModuleType.Maintenance : ModuleType.Text;
        var module = Store(key, key, type);

        Assert.Equal("这是六章手册的默认内容，可以修改正文，不能直接删除。", _library.Delete(module.Id));
        var edited = _library.Get(module.Id)!;
        edited.Scope = ModuleScope.Machine;
        edited.MachineId = _first.Id;
        var refusal = Assert.Throws<InvalidOperationException>(() => _library.Save(edited, "tester"));
        Assert.Equal("这是所有机型使用的默认章节，请保留为全部机型；需要专用内容时请新建一项。", refusal.Message);

        var stored = _library.Get(module.Id)!;
        Assert.Equal(ModuleScope.Builtin, stored.Scope);
        Assert.Null(stored.MachineId);
        Assert.Equal(1, stored.Version);
    }

    [Fact]
    public void Ordinary_unbound_and_unused_content_can_still_be_deleted()
    {
        var ordinary = Store("custom.unused", "普通未使用内容");

        Assert.Null(_library.Delete(ordinary.Id));
        Assert.Null(_library.Get(ordinary.Id));
    }

    [Fact]
    public void Existing_manual_shows_the_latest_version_when_a_bound_shared_module_is_edited()
    {
        var action = Store("action.latest", "动作版本", blocks: [new ParagraphBlock { Text = "版本一" }]);
        _six.SetBindings(_first.Id, actionModuleIds: [action.Id]);
        var created = _six.Create(_first.Id, "跟随最新版手册", "LATEST-001").Manual;
        var loaded = new ManualService(_factory, new SettingsService(_factory), new AssetStore(_paths)).Load(created.Id)!;
        var chapterTwo = loaded.Roots.OrderBy(node => node.SortOrder).ElementAt(1);
        var node = Assert.Single(chapterTwo.OrderedChildren);
        Assert.Equal(((int?)action.Id, (int?)null), (node.ModuleId, node.PinnedVersion));
        var edited = _library.Get(action.Id)!;
        edited.Blocks = [new ParagraphBlock { Text = "版本二" }];

        _library.Save(edited, "tester");

        var reloaded = new ManualService(_factory, new SettingsService(_factory), new AssetStore(_paths)).Load(created.Id)!;
        var followingNode = Assert.Single(reloaded.Roots.OrderBy(root => root.SortOrder).ElementAt(1).OrderedChildren);
        var content = new ManualService(_factory, new SettingsService(_factory), new AssetStore(_paths))
            .LoadNodeContent(followingNode)!;
        Assert.Equal(2, content.Version);
        Assert.Equal("版本二", Assert.IsType<ParagraphBlock>(Assert.Single(content.Blocks)).Text);
        Assert.Equal(2, _library.Get(action.Id)!.Version);
    }

    private Module Store(string key, string title, ModuleType type = ModuleType.Text,
        ModuleScope scope = ModuleScope.Builtin, List<Block>? blocks = null) =>
        _library.Create(new Module
        {
            Key = key,
            Title = title,
            Type = type,
            Scope = scope,
            Blocks = blocks ?? [new ParagraphBlock { Text = title }],
        }, "tester");
}
