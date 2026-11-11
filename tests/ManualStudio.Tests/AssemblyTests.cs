using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;

namespace ManualStudio.Tests;

public class ReleaseRulesTests
{
    [Theory]
    [InlineData(IssueSeverity.Error, "node.missing-module", true)]
    [InlineData(IssueSeverity.Warning, "content.pending", true)]
    [InlineData(IssueSeverity.Warning, "variable.missing", true)]
    [InlineData(IssueSeverity.Warning, "screen.element-undescribed", true)]
    [InlineData(IssueSeverity.Warning, "review.opposite", false)]
    [InlineData(IssueSeverity.Info, "module.update-available", false)]
    public void Formal_releases_stop_on_incomplete_content(IssueSeverity severity, string code, bool blocks)
    {
        var issue = new Issue(severity, code, "x");
        Assert.Equal(blocks, ReleaseRules.Blocks(issue));
        Assert.Equal(!blocks && severity == IssueSeverity.Warning, ReleaseRules.NeedsConfirmation(issue));
    }
}

public class AssemblyTests
{
    private readonly InMemoryModuleStore _store = new();

    [Fact]
    public void ResolveKey_prefers_machine_then_base_machine_then_series_then_builtin()
    {
        var baseMachine = TestData.Machine(1, "OLD");
        baseMachine.SeriesId = 7;
        var machine = TestData.Machine(2, "NEW");
        var lineage = TestData.Lineage(machine, baseMachine);
        var resolver = new ModuleResolver(_store);

        var builtin = _store.Add(TestData.Text("safety", "內建"));
        Assert.Same(builtin, resolver.ResolveKey("safety", lineage));

        var series = _store.Add(TestData.Text("safety", "系列", ModuleScope.Series));
        series.SeriesId = 7;
        Assert.Same(series, resolver.ResolveKey("safety", lineage));

        var inherited = _store.Add(TestData.Text("safety", "舊機型", ModuleScope.Machine));
        inherited.MachineId = 1;
        Assert.Same(inherited, resolver.ResolveKey("safety", lineage));

        var own = _store.Add(TestData.Text("safety", "本機型", ModuleScope.Machine));
        own.MachineId = 2;
        Assert.Same(own, resolver.ResolveKey("safety", lineage));

        var otherMachine = _store.Add(TestData.Text("other", "別的機型", ModuleScope.Machine));
        otherMachine.MachineId = 99;
        Assert.Null(resolver.ResolveKey("other", lineage));
    }

    [Fact]
    public void ResolveSlot_returns_one_module_per_key_in_sort_order_and_skips_excluded_keys()
    {
        var machine = TestData.Machine(1, "M");
        var lineage = TestData.Lineage(machine);
        Module Screen(string key, string title, int order, ModuleScope scope)
        {
            var module = _store.Add(new Module { Key = key, Title = title, Type = ModuleType.Screen, Scope = scope, SortOrder = order });
            if (scope == ModuleScope.Machine)
                module.MachineId = 1;
            return module;
        }

        Screen("hmi.manual", "手動畫面（內建）", 2, ModuleScope.Builtin);
        var manualOwn = Screen("hmi.manual", "手動畫面", 2, ModuleScope.Machine);
        var auto = Screen("hmi.auto", "自動畫面", 1, ModuleScope.Machine);
        Screen("hmi.alarm", "異常履歷", 0, ModuleScope.Builtin);

        var slot = new ModuleResolver(_store).ResolveSlot(ModuleType.Screen, lineage, new HashSet<string> { "hmi.alarm" });

        Assert.Equal([auto, manualOwn], slot);
    }

    [Fact]
    public void Build_creates_chapters_resolves_keys_applies_conditions_and_follows_library_versions()
    {
        var machine = TestData.Machine(1, "CSZR-103C", "Robot");
        var lineage = TestData.Lineage(machine);
        var safety = _store.Add(TestData.Text("safety", "基本安全知識", ModuleScope.Builtin, "內容"));
        _store.Update(safety, new ParagraphBlock { Text = "v2" });
        var robotOnly = _store.Add(TestData.Text("robot", "機器人", ModuleScope.Builtin, "x"));
        robotOnly.Condition = Condition.Parse("Robot");
        var noReader = _store.Add(TestData.Text("reader", "讀碼", ModuleScope.Builtin, "x"));
        noReader.Condition = Condition.Parse("讀碼");
        var screen = _store.Add(new Module { Key = "hmi.auto", Title = "自動畫面", Type = ModuleType.Screen, Scope = ModuleScope.Machine, MachineId = 1 });

        var template = new ManualTemplate
        {
            Nodes =
            [
                new TemplateNode { Kind = NodeKind.Chapter, Title = "安全", Children =
                [
                    new TemplateNode { Kind = NodeKind.Module, ModuleKey = "safety" },
                    new TemplateNode { Kind = NodeKind.Module, ModuleKey = "robot" },
                    new TemplateNode { Kind = NodeKind.Module, ModuleKey = "reader" },
                    new TemplateNode { Kind = NodeKind.Module, ModuleKey = "does-not-exist" },
                ]},
                new TemplateNode { Kind = NodeKind.Chapter, Title = "人機介面", Children =
                [
                    new TemplateNode { Kind = NodeKind.Slot, SlotType = ModuleType.Screen },
                ]},
                new TemplateNode { Kind = NodeKind.Chapter, Title = "選配", Condition = Condition.Parse("讀碼") },
            ],
        };

        var (manual, warnings) = ManualBuilder.Build(template, lineage, _store, "說明書", "NO-1");

        Assert.Equal(["安全", "人機介面"], manual.Roots.Select(n => n.Title));
        var safetyChapter = manual.Roots.First();
        Assert.Equal([safety.Id, robotOnly.Id], safetyChapter.OrderedChildren.Select(n => n.ModuleId));
        Assert.Null(safetyChapter.OrderedChildren.First().PinnedVersion);
        var screenNode = manual.Roots.Last().OrderedChildren.Single();
        Assert.Equal(screen.Id, screenNode.ModuleId);
        Assert.Null(screenNode.PinnedVersion);
        Assert.Single(warnings);
        Assert.Contains("does-not-exist", warnings[0]);
        Assert.Equal(5, manual.Nodes.Count);
    }

    [Fact]
    public void Tree_operations_keep_order_and_parentage_consistent()
    {
        var manual = new Manual();
        var a = ManualTree.AddChapter(manual, null, "A");
        var b = ManualTree.AddChapter(manual, null, "B");
        var c = ManualTree.AddChapter(manual, null, "C");
        var child = ManualTree.AddChapter(manual, b, "B1");

        Assert.True(ManualTree.MoveDown(manual, a));
        Assert.Equal(["B", "A", "C"], manual.Roots.Select(n => n.Title));

        Assert.True(ManualTree.MoveUp(manual, c));
        Assert.Equal(["B", "C", "A"], manual.Roots.Select(n => n.Title));

        Assert.True(ManualTree.Indent(manual, c));
        Assert.Equal(["B1", "C"], b.OrderedChildren.Select(n => n.Title));
        Assert.Same(b, c.Parent);

        Assert.True(ManualTree.Outdent(manual, child));
        Assert.Equal(["B", "B1", "A"], manual.Roots.Select(n => n.Title));

        ManualTree.Move(manual, a, null, 0);
        Assert.Equal(["A", "B", "B1"], manual.Roots.Select(n => n.Title));

        Assert.Throws<InvalidOperationException>(() => ManualTree.Move(manual, b, c, 0));

        ManualTree.Remove(manual, b);
        Assert.Equal(["A", "B1"], manual.Roots.Select(n => n.Title));
        Assert.DoesNotContain(c, manual.Nodes);
        Assert.Equal([0, 1], manual.Roots.Select(n => n.SortOrder));
    }

    [Fact]
    public void Render_numbers_sections_resolves_variables_and_reports_issues()
    {
        var machine = TestData.Machine(1, "CSZR-103C", "Robot");
        machine.Variables["電源"] = "3相 380V";
        var lineage = TestData.Lineage(machine);

        var about = _store.Add(TestData.Text("about", "有關本手冊", ModuleScope.Builtin, "本手冊適用於 {型號}，編號 {手冊編號}。"));
        var spec = _store.Add(TestData.Text("spec", "規格參數", ModuleScope.Builtin, "電源：{電源}，氣壓：{氣壓}"));
        var excluded = _store.Add(TestData.Text("reader", "讀碼", ModuleScope.Builtin, "x"));
        excluded.Condition = Condition.Parse("讀碼");
        var flow = _store.Add(TestData.Text("flow", "動作說明", ModuleScope.Builtin, "【待確認】沿用舊機型"));
        flow.Blocks.Add(new ParagraphBlock { Text = "僅非 Robot 機型", Condition = Condition.Parse("-Robot") });

        var manual = new Manual { Title = "{型號} 操作說明書", ManualNo = "" };
        ManualTree.AddModule(manual, null, about, numbered: false);
        var chapter = ManualTree.AddChapter(manual, null, "安全與預防");
        ManualTree.AddModule(manual, chapter, excluded);
        ManualTree.AddModule(manual, chapter, spec);
        var second = ManualTree.AddChapter(manual, null, "動作概述");
        ManualTree.AddModule(manual, second, flow);

        var result = new ManualRenderer(_store).Render(manual, lineage);
        var sections = result.Manual.AllSections().ToList();

        Assert.Equal("CSZR-103C 操作說明書", result.Manual.Title);
        Assert.Equal([null, "1", "1.1", "2", "2.1"], sections.Select(s => s.Number));
        Assert.Equal("1.1 規格參數", sections[2].Heading);
        Assert.Equal("電源：3相 380V，氣壓：【待填：氣壓】", ((ParagraphBlock)sections[2].Blocks[0]).Text);
        Assert.Equal("本手冊適用於 CSZR-103C，編號 【待填：手冊編號】。", ((ParagraphBlock)sections[0].Blocks[0]).Text);
        Assert.Single(sections[4].Blocks);

        var codes = result.Issues.Select(i => i.Code).ToList();
        Assert.Contains("manual.no-number", codes);
        Assert.Contains("module.excluded", codes);
        Assert.Contains("content.pending", codes);
        Assert.Equal(2, codes.Count(c => c == "variable.missing"));
        Assert.False(result.HasErrors);
    }

    [Fact]
    public void Library_content_follows_the_latest_version_and_old_pins_can_be_released()
    {
        var lineage = TestData.Lineage(TestData.Machine(1, "M"));
        var module = _store.Add(TestData.Text("safety", "安全", ModuleScope.Builtin, "第一版"));
        var manual = new Manual { ManualNo = "X" };
        var node = ManualTree.AddModule(manual, null, module);
        Assert.Null(node.PinnedVersion);
        _store.Update(module, new ParagraphBlock { Text = "第二版" });

        var renderer = new ManualRenderer(_store);
        var latest = renderer.Render(manual, lineage);
        Assert.Equal("第二版", ((ParagraphBlock)latest.Manual.Sections[0].Blocks[0]).Text);
        Assert.DoesNotContain(latest.Issues, i => i.Code == "module.update-available");

        // A node pinned under the old rule still renders its revision until it is released.
        node.PinnedVersion = 1;
        var pinned = renderer.Render(manual, lineage);
        Assert.Equal("第一版", ((ParagraphBlock)pinned.Manual.Sections[0].Blocks[0]).Text);
        ModuleEditing.UpdateToLatest(node);
        Assert.Null(node.PinnedVersion);
        Assert.Equal("第二版", ((ParagraphBlock)renderer.Render(manual, lineage).Manual.Sections[0].Blocks[0]).Text);
    }

    [Fact]
    public void First_section_titled_like_its_chapter_is_the_chapters_own_text_without_heading_or_number()
    {
        var lineage = TestData.Lineage(TestData.Machine(1, "M"));
        var lead = _store.Add(TestData.Text("action.lead", "動作概述", ModuleScope.Machine, "本機由三段組成。"));
        lead.MachineId = 1;
        var next = _store.Add(TestData.Text("action.next", "上料段", ModuleScope.Machine, "上料說明。"));
        next.MachineId = 1;
        var manual = new Manual { ManualNo = "X" };
        var chapter = ManualTree.AddChapter(manual, null, "動作概述");
        ManualTree.AddModule(manual, chapter, lead);
        ManualTree.AddModule(manual, chapter, next);

        var rendered = new ManualRenderer(_store).Render(manual, lineage).Manual;
        var chapterSection = Assert.Single(rendered.Sections);
        Assert.Equal("1", chapterSection.Number);
        var own = chapterSection.Children[0];
        Assert.True(own.IsLead);
        Assert.Null(own.Number);
        Assert.Equal("本機由三段組成。", ((ParagraphBlock)own.Blocks[0]).Text);
        Assert.False(chapterSection.Children[1].IsLead);
        Assert.Equal("1.1 上料段", chapterSection.Children[1].Heading);
    }

    [Fact]
    public void Render_reports_missing_modules_and_undescribed_screen_elements()
    {
        var lineage = TestData.Lineage(TestData.Machine(1, "M"));
        var screen = _store.Add(new Module
        {
            Key = "hmi.auto",
            Title = "自動畫面",
            Type = ModuleType.Screen,
            Scope = ModuleScope.Machine,
            MachineId = 1,
            Blocks = [new ScreenBlock { Asset = "a.jpg", Elements = [new ScreenElement { Label = "自動" }, new ScreenElement { Label = "清除", Description = "歸零" }] }],
        });
        var manual = new Manual { ManualNo = "X" };
        ManualTree.AddModule(manual, null, screen);
        manual.Nodes.Add(new ManualNode { Kind = NodeKind.Module, ModuleId = 404, SortOrder = 1 });

        var result = new ManualRenderer(_store).Render(manual, lineage, new RenderOptions { AssetExists = _ => false });

        Assert.True(result.HasErrors);
        Assert.Contains(result.Issues, i => i.Code == "screen.element-undescribed" && i.Message.Contains("1 個"));
        Assert.Contains(result.Issues, i => i.Code == "asset.missing");
        Assert.Single(result.Manual.Sections);
    }

    [Fact]
    public void Editing_library_content_creates_a_tracked_machine_override_that_can_be_reverted()
    {
        var machine = TestData.Machine(5, "NEW");
        var lineage = TestData.Lineage(machine);
        var library = _store.Add(TestData.Text("safety", "安全", ModuleScope.Builtin, "原文"));
        var manual = new Manual();
        var node = ManualTree.AddModule(manual, null, library);

        Assert.True(ModuleResolver.RequiresCopyOnEdit(library, lineage));
        var copy = _store.Add(ModuleEditing.CreateMachineCopy(library, library.Version, lineage,
            "安全（本機型）", [new ParagraphBlock { Text = "修改後" }], null, trackBase: true));
        ModuleEditing.Attach(node, copy);

        Assert.Equal(NodeMode.Override, node.Mode);
        Assert.Null(node.PinnedVersion);
        Assert.Equal(5, copy.MachineId);
        Assert.Equal("safety", copy.Key);
        Assert.False(ModuleResolver.RequiresCopyOnEdit(copy, lineage));
        Assert.Same(copy, new ModuleResolver(_store).ResolveKey("safety", lineage));

        Assert.True(ModuleEditing.RevertToLibrary(node, copy, _store));
        Assert.Equal(library.Id, node.ModuleId);
        Assert.Equal(NodeMode.Reference, node.Mode);
        Assert.Null(node.PinnedVersion);
    }
}
