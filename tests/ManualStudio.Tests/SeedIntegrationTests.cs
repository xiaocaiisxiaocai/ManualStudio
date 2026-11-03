using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using ManualStudio.Export;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

/// <summary>End-to-end over a real SQLite database seeded with the shipped builtin library.</summary>
public sealed class SeedIntegrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-data-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly AssetStore _assets;
    private readonly SettingsService _settings;
    private readonly ManualService _manuals;
    private readonly MachineService _machines;
    private readonly LibraryService _library;

    public SeedIntegrationTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        _assets = new AssetStore(_paths);
        _settings = new SettingsService(_factory);
        _manuals = new ManualService(_factory, _settings, _assets);
        _machines = new MachineService(_factory);
        _library = new LibraryService(_factory);

        var seed = SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory)
            ?? throw new InvalidOperationException("data/seed not found");
        Assert.True(DataBootstrap.Initialize(_paths, _factory, _assets, seed));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private Manual CreateSampleManual()
    {
        var machine = _machines.List().Single(m => m.Code == "CSZR-103C");
        var template = _manuals.Templates().Single(t => t.Name == "標準操作說明書");
        var result = _manuals.Create(machine.Id, template.Id, "{機型名稱} {型號} 操作說明書", "SAA-103C-OM-001");
        Assert.Empty(result.Warnings);
        return _manuals.Load(result.Manual.Id)!;
    }

    [Fact]
    public void Seeded_library_builds_the_sample_manual_with_expected_structure_and_issues()
    {
        Assert.False(DataBootstrap.Initialize(_paths, _factory, _assets, SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory)));

        var manual = CreateSampleManual();
        var result = _manuals.Render(manual);
        var top = result.Manual.Sections;

        Assert.Equal("TRAY式雙工位收放板機 CSZR-103C 操作說明書", result.Manual.Title);
        Assert.Equal(
            ["有關本手冊", "1 安全與預防", "2 動作概述", "3 人機介面操作說明", "4 故障訊息及排除方法", "5 維護與保養", "6 耗材清單"],
            top.Select(s => s.Heading));
        var hmi = top[3].Children.Select(s => s.Heading).ToList();
        Assert.Equal(15, hmi.Count);
        Assert.Equal("3.1 畫面切換", hmi[0]);
        Assert.Equal("3.3 自動畫面", hmi[2]);
        Assert.Equal("3.15 維修服務資訊畫面", hmi[14]);

        // The Delta servo pages need feature 台達伺服, which CSZR-103C (Inovance servo) does not have.
        Assert.DoesNotContain(result.Manual.AllSections(), s => s.Title.Contains("台達"));

        var spec = result.Manual.AllSections().Single(s => s.Title == "規格參數");
        var specRows = ((TableBlock)spec.Blocks[0]).Rows;
        Assert.Contains(specRows, r => r[1] == "3相 380V 50Hz");
        Assert.Contains(specRows, r => r[1] == "【待填：HMI型號】");

        Assert.False(result.HasErrors, string.Join("\n", result.Issues.Select(i => i.Message)));
        Assert.DoesNotContain(result.Issues, i => i.Code == "asset.missing");
        Assert.Contains(result.Issues, i => i.Code == "variable.missing" && i.Message.Contains("HMI型號"));
        Assert.Contains(result.Issues, i => i.Code == "screen.element-undescribed" && i.Message.Contains("自動畫面"));
        Assert.Equal(6, result.Issues.Count(i => i.Code == "content.pending"));
        // The curated seed must not trip the proofreading rules (no false positives on clean content).
        Assert.DoesNotContain(result.Issues, i => i.Code.StartsWith("review."));
    }

    [Fact]
    public void Editing_a_builtin_module_from_a_manual_creates_an_override_and_reverting_removes_it()
    {
        var manual = CreateSampleManual();
        var node = manual.Nodes.Single(n => n.ModuleId is int id && _library.Get(id)!.Key == "safety.basic");
        var libraryModule = _library.Get(node.ModuleId!.Value)!;
        var content = _manuals.LoadNodeContent(node)!;

        var edited = content.Blocks.Select(b => b.Clone()).ToList();
        edited.Insert(0, new ParagraphBlock { Text = "本機型專用說明。" });
        var copy = _manuals.SaveNodeContent(manual, node, content.Title, edited, content.Condition, "tester");

        Assert.Equal(ModuleScope.Machine, copy.Scope);
        Assert.Equal(libraryModule.Id, copy.BaseModuleId);
        Assert.Equal(NodeMode.Override, node.Mode);
        Assert.Equal(1, _library.Get(libraryModule.Id)!.Version);

        var reloaded = _manuals.Load(manual.Id)!;
        var rendered = _manuals.Render(reloaded).Manual.AllSections().Single(s => s.Title == "基本安全知識");
        Assert.Equal("本機型專用說明。", ((ParagraphBlock)rendered.Blocks[0]).Text);

        var overrideNode = reloaded.Nodes.Single(n => n.ModuleId == copy.Id);
        Assert.True(_manuals.RevertToLibrary(reloaded, overrideNode));
        Assert.Null(_library.Get(copy.Id));
        Assert.Equal(libraryModule.Id, _manuals.Load(manual.Id)!.Nodes.Single(n => n.ModuleId == libraryModule.Id).ModuleId);
    }

    [Fact]
    public void Structure_changes_persist_and_library_saves_create_versions()
    {
        var manual = CreateSampleManual();
        var chapters = manual.Roots.ToList();
        ManualTree.MoveUp(manual, chapters[^1]);
        _manuals.SaveStructure(manual);
        var titles = _manuals.Load(manual.Id)!.Roots.Select(n => n.Title).ToList();
        Assert.Equal("耗材清單", titles[^2]);

        var module = _library.List(new ModuleQuery(Search: "觸控螢幕")).Single();
        module.Blocks.Add(new ParagraphBlock { Text = "新增一條。" });
        var saved = _library.Save(module, "tester");
        Assert.Equal(2, saved.Version);
        Assert.Equal([2, 1], _library.Revisions(module.Id).Select(r => r.Version));

        var rolledBack = _library.Rollback(module.Id, 1, "tester");
        Assert.Equal(3, rolledBack.Version);
        Assert.DoesNotContain(rolledBack.Blocks.OfType<ParagraphBlock>(), p => p.Text == "新增一條。");
        Assert.NotNull(_library.Delete(module.Id));
    }

    [Fact]
    public void Sample_manual_exports_to_a_valid_docx_with_all_images()
    {
        var manual = CreateSampleManual();
        var rendered = _manuals.Render(manual).Manual;
        var output = Path.Combine(_root, "sample.docx");

        DocxExporter.Export(rendered, output, new ExportOptions
        {
            ResolveAsset = _assets.GetPath,
            CoverLogoPath = _assets.GetPath(_settings.Get(SettingKeys.CoverLogo)!),
        });

        using var document = WordprocessingDocument.Open(output, false);
        var errors = new OpenXmlValidator().Validate(document).Take(5).Select(e => e.Description).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        Assert.DoesNotContain("圖片遺失", document.MainDocumentPart!.Document!.Body!.InnerText);
        // Logo + flow chart + 11 machine screenshots + 3 builtin screens (the Delta pages are excluded).
        Assert.Equal(16, document.MainDocumentPart.ImageParts.Count());

        // Keep a copy next to the UI snapshots for manual review in Word.
        var outDir = Path.Combine(SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory)!, "..", "..", "out");
        Directory.CreateDirectory(outDir);
        File.Copy(output, Path.Combine(outDir, "CSZR-103C 操作說明書（示範）.docx"), overwrite: true);
    }

    [Fact]
    public void Derived_machine_inherits_screens_and_can_be_saved_as_template()
    {
        var baseMachine = _machines.List().Single(m => m.Code == "CSZR-103C");
        var derived = _machines.Derive(baseMachine.Id, "CSZR-103D", "TRAY式雙工位收放板機（改）");
        Assert.Equal(baseMachine.Features, derived.Features);

        var template = _manuals.Templates().Single();
        var built = _manuals.Create(derived.Id, template.Id, "{型號} 操作說明書", "X");
        var rendered = _manuals.Render(_manuals.Load(built.Manual.Id)!);
        Assert.Equal("CSZR-103D 操作說明書", rendered.Manual.Title);
        Assert.Contains(rendered.Manual.AllSections(), s => s.Title == "自動畫面");
        Assert.Contains(rendered.Manual.AllSections(), s => s.Blocks.OfType<TableBlock>().Any(t => t.Rows.Any(r => r.Contains("3相 380V 50Hz"))));

        var saved = _manuals.SaveAsTemplate(_manuals.Load(built.Manual.Id)!, "TRAY 機型骨架", null);
        var hmiChapter = saved.Nodes.Single(n => n.Title == "人機介面操作說明");
        Assert.Contains(hmiChapter.Children, n => n.Kind == NodeKind.Slot && n.SlotType == ModuleType.Screen);
        Assert.Equal("此機型已有手冊，請先刪除手冊。", _machines.Delete(derived.Id));
    }

    [Fact]
    public void Creating_a_module_and_its_first_revision_is_atomic()
    {
        using var db = _factory.Create();
        db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_revision BEFORE INSERT ON ModuleRevisions BEGIN SELECT RAISE(FAIL, 'revision failed'); END;");
        var module = new Module
        {
            Key = "test.atomic",
            Title = "原子建立",
            Type = ModuleType.Text,
            Scope = ModuleScope.Builtin,
            Blocks = [new ParagraphBlock { Text = "內容" }],
        };

        Assert.Throws<DbUpdateException>(() => new EfModuleStore(db).Add(module, "tester", "建立"));

        db.ChangeTracker.Clear();
        Assert.False(db.Modules.Any(m => m.Key == "test.atomic"));
    }

    [Fact]
    public void Startup_refuses_to_seed_over_a_partial_library()
    {
        using (var db = _factory.Create())
        {
            db.Modules.ExecuteDelete();
            Assert.NotEmpty(db.Machines);
        }

        var error = Assert.Throws<InvalidDataException>(() => DataBootstrap.Initialize(_paths, _factory, _assets,
            SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory)));

        Assert.Contains("模块库为空", error.Message);
        using var check = _factory.Create();
        Assert.Single(check.Machines);
        Assert.Empty(check.Modules);
    }
}
