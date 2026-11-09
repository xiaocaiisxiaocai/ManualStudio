using System.Text.Json;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public sealed class ChapterCatalogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("manual-chapters-").FullName;
    private readonly DataContextFactory _factory;
    private readonly LibraryService _library;
    private readonly ManualChapterCatalogService _catalog;

    public ChapterCatalogTests()
    {
        var paths = new AppPaths(_root);
        paths.EnsureCreated();
        _factory = new DataContextFactory(paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _library = new LibraryService(_factory);
        _catalog = new ManualChapterCatalogService(_factory);
    }

    [Fact]
    public void Conservative_defaults_cover_known_keys_and_types_without_guessing_unknown_text_or_images()
    {
        var expected = new Dictionary<Module, ManualChapter>
        {
            [Store("safety.basic")] = ManualChapter.Safety,
            [Store("spec.machine")] = ManualChapter.Safety,
            [Store("terms.controls")] = ManualChapter.Safety,
            [Store("motion.sequence")] = ManualChapter.Action,
            [Store("action.startup")] = ManualChapter.Action,
            [Store("operation.shutdown")] = ManualChapter.Action,
            [Store("hmi.auto")] = ManualChapter.Hmi,
            [Store("screen.manual")] = ManualChapter.Hmi,
            [Store("fault.codes")] = ManualChapter.Fault,
            [Store("alarm.list")] = ManualChapter.Fault,
            [Store("maintenance.general")] = ManualChapter.Maintenance,
            [Store("bom.mechanical")] = ManualChapter.Parts,
            [Store("parts.electrical")] = ManualChapter.Parts,
            [Store("front.about")] = ManualChapter.Unclassified,
            [Store("free.text")] = ManualChapter.Unclassified,
            [Store("safetyish.text")] = ManualChapter.Unclassified,
            [Store("manual.import.copy")] = ManualChapter.Unclassified,
            [Store("six.spec.1.copy", ModuleType.Spec)] = ManualChapter.Safety,
            [Store("m1.local.copy")] = ManualChapter.Unclassified,
            [Store("free.image", ModuleType.Image)] = ManualChapter.Unclassified,
            [Store("typed.spec", ModuleType.Spec)] = ManualChapter.Safety,
            [Store("typed.screen", ModuleType.Screen)] = ManualChapter.Hmi,
            [Store("typed.fault", ModuleType.FaultTable)] = ManualChapter.Fault,
            [Store("typed.light", ModuleType.SignalLight)] = ManualChapter.Fault,
            [Store("typed.vendor", ModuleType.VendorDoc)] = ManualChapter.Unclassified,
            [Store("typed.maintenance", ModuleType.Maintenance)] = ManualChapter.Maintenance,
            [Store("typed.bom", ModuleType.Bom)] = ManualChapter.Parts,
        };

        foreach (var (module, chapter) in expected)
            Assert.Equal(chapter, _catalog.GetChapter(module));

        var entries = _catalog.List();
        Assert.Equal(expected.Count, entries.Count);
        Assert.All(entries, entry => Assert.False(entry.IsExplicit));
        Assert.False(entries.Single(entry => entry.Module.Key == "manual.import.copy").IsReusable);
        Assert.False(entries.Single(entry => entry.Module.Key == "six.spec.1.copy").IsReusable);
        Assert.False(entries.Single(entry => entry.Module.Key == "m1.local.copy").IsReusable);
        Assert.True(entries.Single(entry => entry.Module.Key == "free.text").IsReusable);

        var unknown = expected.Keys.Single(module => module.Key == "free.text");
        var version = unknown.Version;
        _catalog.SetChapter(unknown.Id, ManualChapter.Action);
        var changed = _catalog.List().Single(entry => entry.Module.Id == unknown.Id);
        Assert.Equal(ManualChapter.Action, changed.Chapter);
        Assert.True(changed.IsExplicit);
        Assert.Equal(version, _library.Get(unknown.Id)!.Version);

        // An explicit zero is a durable decision, not the absence of a setting.
        var fault = expected.Keys.Single(module => module.Key == "fault.codes");
        _catalog.SetChapter(fault.Id, ManualChapter.Unclassified);
        Assert.Equal(ManualChapter.Unclassified, _catalog.GetChapter(fault));
        Assert.True(_catalog.List().Single(entry => entry.Module.Id == fault.Id).IsExplicit);
    }

    [Fact]
    public void Derived_modules_inherit_base_classification_and_a_corrupt_cycle_is_bounded()
    {
        var source = Store("free.source");
        _catalog.SetChapter(source.Id, ManualChapter.Hmi);
        var derived = Store("free.derived", baseModuleId: source.Id);
        Assert.Equal(ManualChapter.Hmi, _catalog.GetChapter(derived));

        _catalog.SetChapter(derived.Id, ManualChapter.Maintenance);
        Assert.Equal(ManualChapter.Maintenance, _catalog.GetChapter(derived));

        var first = Store("action.cycle");
        var second = Store("fault.cycle");
        using (var db = _factory.Create())
        {
            db.Modules.Find(first.Id)!.BaseModuleId = second.Id;
            db.Modules.Find(second.Id)!.BaseModuleId = first.Id;
            db.SaveChanges();
        }
        Assert.Equal(ManualChapter.Action, _catalog.GetChapter(first));
        Assert.Equal(ManualChapter.Fault, _catalog.GetChapter(second));
    }

    [Fact]
    public void Six_chapter_candidates_use_catalog_visibility_and_binding_classifies_only_unclassified_modules()
    {
        var machines = new MachineService(_factory);
        var target = machines.Save(new Machine { Code = "CAT-1", Name = "目标" });
        var other = machines.Save(new Machine { Code = "CAT-2", Name = "其他" });
        var action = Store("action.visible");
        var fault = Store("fault.visible");
        var unknown = Store("free.selected");
        var safety = Store("spec.not-action", ModuleType.Text);
        var hidden = Store("action.hidden", ModuleType.Text, ModuleScope.Machine, other.Id);
        var delta = Store("fault.delta", condition: new Condition { AllOf = ["Delta"] });
        var perManual = Store("manual.import.action");
        _catalog.SetChapter(perManual.Id, ManualChapter.Action);
        var service = new SixChapterManualService(_factory);

        Assert.Contains(service.ListCandidates(target.Id, SixChapterSection.Action), module => module.Id == action.Id);
        Assert.DoesNotContain(service.ListCandidates(target.Id, SixChapterSection.Action), module =>
            module.Id == fault.Id || module.Id == unknown.Id || module.Id == safety.Id || module.Id == hidden.Id || module.Id == perManual.Id);
        Assert.Contains(service.ListCandidates(target.Id, SixChapterSection.Fault), module => module.Id == fault.Id);
        Assert.DoesNotContain(service.ListCandidates(target.Id, SixChapterSection.Fault), module => module.Id == delta.Id);
        var conditionError = Assert.Throws<InvalidOperationException>(() => service.SetBindings(target.Id, [], [delta.Id]));
        Assert.Contains("适用条件", conditionError.Message);
        target.Features = ["Delta"];
        machines.Save(target);
        Assert.Contains(service.ListCandidates(target.Id, SixChapterSection.Fault), module => module.Id == delta.Id);

        service.SetBindings(target.Id, [perManual.Id], []);
        Assert.Contains(service.ListCandidates(target.Id, SixChapterSection.Action), module => module.Id == perManual.Id);
        Assert.True(_catalog.List().Single(entry => entry.Module.Id == perManual.Id).IsReusable);

        service.SetBindings(target.Id, [unknown.Id], []);
        Assert.Equal(ManualChapter.Action, _catalog.GetChapter(unknown));
        Assert.Contains(service.ListCandidates(target.Id, SixChapterSection.Action), module => module.Id == unknown.Id);
        Assert.Equal([unknown.Id], service.GetBindings(target.Id).ActionModuleIds);

        var wrong = Assert.Throws<InvalidOperationException>(() => service.SetBindings(target.Id, [fault.Id], null));
        Assert.Contains("第 4 章", wrong.Message);
        Assert.Equal([unknown.Id], service.GetBindings(target.Id).ActionModuleIds);

        var bound = Assert.Throws<InvalidOperationException>(() => _catalog.SetChapter(unknown.Id, ManualChapter.Fault));
        Assert.Contains("先解除绑定", bound.Message);
        service.SetBindings(target.Id, [], null);
        _catalog.SetChapter(unknown.Id, ManualChapter.Fault);
        Assert.Equal(ManualChapter.Fault, _catalog.GetChapter(unknown));
    }

    [Fact]
    public void Reclassifying_a_base_cannot_invalidate_a_bound_derived_module_and_unrelated_bad_bindings_do_not_block()
    {
        var machine = new MachineService(_factory).Save(new Machine { Code = "CAT-BASE", Name = "派生分类" });
        var source = Store("action.source");
        var derived = Store("free.derived-action", baseModuleId: source.Id);
        var unrelatedBad = Store("fault.legacy-bad");
        var independent = Store("free.independent");
        var service = new SixChapterManualService(_factory);
        service.SetBindings(machine.Id, [derived.Id], []);

        // Add a validly encoded historical mismatch without going through the guarded public API.
        using (var db = _factory.Create())
        {
            var key = $"six-chapter.bindings.{machine.Id}";
            db.Settings.Find(key)!.Value = JsonSerializer.Serialize(new
            {
                TemplateVersion = SixChapterManualService.CurrentTemplateVersion,
                ActionModuleIds = new[] { derived.Id, unrelatedBad.Id },
                FaultModuleIds = Array.Empty<int>(),
            });
            db.SaveChanges();
        }

        var error = Assert.Throws<InvalidOperationException>(() => _catalog.SetChapter(source.Id, ManualChapter.Fault));
        Assert.Contains("派生模块", error.Message);
        Assert.Contains("先解除绑定", error.Message);
        Assert.Equal(ManualChapter.Action, _catalog.GetChapter(derived));

        // The unrelated legacy mismatch is not in this classification change's affected set.
        _catalog.SetChapter(independent.Id, ManualChapter.Maintenance);
        Assert.Equal(ManualChapter.Maintenance, _catalog.GetChapter(independent));
    }

    [Fact]
    public void Create_warns_and_skips_a_legacy_misclassified_binding_but_pins_valid_modules()
    {
        var machines = new MachineService(_factory);
        var machine = machines.Save(new Machine { Code = "CAT-3", Name = "制册", Features = ["Delta"] });
        var valid = Store("action.valid");
        var stale = Store("action.stale");
        var conditional = Store("fault.delta", condition: new Condition { AllOf = ["Delta"] });
        var service = new SixChapterManualService(_factory);
        service.SetBindings(machine.Id, [valid.Id, stale.Id], [conditional.Id]);

        // Simulate a legacy/external settings edit. The public catalog API refuses this while a binding exists.
        using (var db = _factory.Create())
        {
            var key = ManualChapterCatalogService.SettingPrefix + stale.Id;
            db.Settings.Add(new AppSetting { Key = key, Value = ((int)ManualChapter.Fault).ToString() });
            db.SaveChanges();
        }
        machine.Features = [];
        machines.Save(machine);

        var result = service.Create(machine.Id, "六章测试手册", "CAT-3-001");
        Assert.Contains(result.Warnings, warning => warning.Contains(stale.Title) && warning.Contains("第 2 章"));
        Assert.Contains(result.Warnings, warning => warning.Contains(conditional.Title) && warning.Contains("适用条件"));
        Assert.DoesNotContain(result.Manual.Nodes, node => node.ModuleId == stale.Id);
        Assert.DoesNotContain(result.Manual.Nodes, node => node.ModuleId == conditional.Id);
        var validNode = Assert.Single(result.Manual.Nodes, node => node.ModuleId == valid.Id);
        Assert.Equal(valid.Version, validNode.PinnedVersion);
        Assert.Equal([valid.Id, stale.Id], service.GetBindings(machine.Id).ActionModuleIds);
    }

    [Fact]
    public void Create_respects_reclassified_standard_keys_in_chapters_one_and_five()
    {
        var machine = new MachineService(_factory).Save(new Machine { Code = "CAT-STD", Name = "标准分类" });
        var safety = Store("safety.basic", blocks: [new ParagraphBlock { Text = "不应带入第1章" }]);
        var maintenance = Store("maintenance.general", ModuleType.Maintenance,
            blocks: [new ParagraphBlock { Text = "不应带入第5章" }]);
        var spec = Store("spec.basic", ModuleType.Spec, blocks: [new ParagraphBlock { Text = "不应复制的规格" }]);
        _catalog.SetChapter(safety.Id, ManualChapter.Action);
        _catalog.SetChapter(maintenance.Id, ManualChapter.Fault);
        _catalog.SetChapter(spec.Id, ManualChapter.Action);

        var result = new SixChapterManualService(_factory).Create(machine.Id, "标准分类测试", "CAT-STD-001");
        Assert.DoesNotContain(result.Manual.Nodes, node => node.ModuleId == safety.Id || node.ModuleId == maintenance.Id);
        Assert.Contains(result.Warnings, warning => warning.Contains("safety.basic") && warning.Contains("第 1 章"));
        Assert.Contains(result.Warnings, warning => warning.Contains("maintenance.general") && warning.Contains("第 5 章"));
        Assert.Contains(result.Warnings, warning => warning.Contains("spec.basic") && warning.Contains("未复制"));

        using var db = _factory.Create();
        var localSpecId = result.Manual.Nodes.Single(node => node.Mode == NodeMode.Local && node.Parent == result.Manual.Roots.First()).ModuleId!.Value;
        Assert.Empty(db.Modules.AsNoTracking().Single(module => module.Id == localSpecId).Blocks);
    }

    private Module Store(string key, ModuleType type = ModuleType.Text, ModuleScope scope = ModuleScope.Builtin,
        int? machineId = null, int? baseModuleId = null, Condition? condition = null, List<Block>? blocks = null) => _library.Create(new Module
    {
        Key = key,
        Title = key,
        Type = type,
        Scope = scope,
        MachineId = machineId,
        BaseModuleId = baseModuleId,
        Condition = condition,
        Blocks = blocks ?? [],
    }, "test");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
