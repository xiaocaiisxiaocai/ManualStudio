using System.IO.Compression;
using ManualStudio.Assembly;
using ManualStudio.Core.Content;
using ManualStudio.Core.Json;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public class TextDiffTests
{
    [Fact]
    public void Lines_show_what_was_removed_and_added()
    {
        var diff = TextDiff.Lines(["標題", "按此鍵可使設備啟動。", "共同", "舊的"], ["標題", "按此鍵可使設備運轉。", "共同", "新增一行"]);

        Assert.Equal(
            [
                (DiffKind.Same, "標題"), (DiffKind.Removed, "按此鍵可使設備啟動。"), (DiffKind.Added, "按此鍵可使設備運轉。"),
                (DiffKind.Same, "共同"), (DiffKind.Removed, "舊的"), (DiffKind.Added, "新增一行"),
            ],
            diff.Select(d => (d.Kind, d.Text)));
        Assert.All(TextDiff.Lines(["a"], ["a"]), d => Assert.Equal(DiffKind.Same, d.Kind));
        Assert.Equal([DiffKind.Added, DiffKind.Added], TextDiff.Lines([], ["x", "y"]).Select(d => d.Kind));
        Assert.Equal("【標題】安全", TextDiff.ModuleLines("安全", [new ParagraphBlock { Text = "內容" }])[0]);
    }
}

public sealed class LibraryPackTests : IDisposable
{
    private readonly List<string> _folders = [];

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var folder in _folders)
            Directory.Delete(folder, recursive: true);
    }

    private sealed record Site(AppPaths Paths, DataContextFactory Factory, AssetStore Assets, LibraryPackService Packs,
        LibraryService Library, LabelService Labels, TermService Terms, ManualService Manuals);

    private Site NewSite(bool seeded)
    {
        var root = Directory.CreateTempSubdirectory("ms-pack-").FullName;
        _folders.Add(root);
        var paths = new AppPaths(root);
        var factory = new DataContextFactory(paths);
        var assets = new AssetStore(paths);
        DataBootstrap.Initialize(paths, factory, assets, seeded ? SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory) : null);
        return new Site(paths, factory, assets, new LibraryPackService(factory, assets, "1.0.0+test"), new LibraryService(factory),
            new LabelService(factory), new TermService(factory), new ManualService(factory, new SettingsService(factory), assets));
    }

    private string Export(Site site)
    {
        var path = Path.Combine(site.Paths.ExportsDir, "pack.zip");
        Directory.CreateDirectory(site.Paths.ExportsDir);
        site.Packs.Export(path, "tester");
        return path;
    }

    private static List<string> SettingsSnapshot(Site site)
    {
        using var db = site.Factory.Create();
        return db.Settings.AsNoTracking().OrderBy(setting => setting.Key)
            .Select(setting => setting.Key + "=" + setting.Value).ToList();
    }

    [Fact]
    public void A_pack_brings_the_shared_library_to_an_empty_database()
    {
        var source = NewSite(seeded: true);
        var pack = Export(source);
        using (var zip = ZipFile.OpenRead(pack))
        {
            Assert.Contains(zip.Entries, e => e.FullName == "pack.json");
            Assert.Contains(zip.Entries, e => e.FullName == "assets/builtin-alarm-history.jpg");
            Assert.DoesNotContain(zip.Entries, e => e.FullName == "assets/cszr103c-auto.jpg");
        }
        var target = NewSite(seeded: false);

        var preview = target.Packs.Preview(pack);
        Assert.Empty(target.Library.List(new ModuleQuery()));
        var report = target.Packs.Import(pack, "importer");

        var shared = source.Library.List(new ModuleQuery()).Where(m => m.Scope != ModuleScope.Machine).ToList();
        var imported = target.Library.List(new ModuleQuery());
        Assert.Equal(shared.Select(m => m.Key).Order(), imported.Select(m => m.Key).Order());
        Assert.DoesNotContain(imported, m => m.Scope == ModuleScope.Machine);
        Assert.Equal(preview.Categories.Select(c => c.Added), report.Categories.Select(c => c.Added));
        Assert.Equal(shared.Count, report.Categories.Single(c => c.Name == "模块").Added);
        Assert.Equal(source.Labels.List().Count, target.Labels.List().Count);
        Assert.Equal(29, target.Terms.List().Count);
        Assert.Single(target.Manuals.Templates());
        Assert.All(imported.SelectMany(m => m.Blocks).OfType<ImageBlock>(), image => Assert.True(target.Assets.Exists(image.Asset), image.Asset));
        Assert.Contains("由模块库包导入", target.Library.Revisions(imported[0].Id).Single().Note);

        // Importing the same pack again changes nothing.
        Assert.Equal(0, target.Packs.Import(pack, "importer").Changes);
    }

    [Fact]
    public void A_pack_roundtrips_zero_and_custom_chapters_by_target_id_without_bumping_module_versions()
    {
        var source = NewSite(seeded: false);
        Module Add(Site site, string key) => site.Library.Create(new Module
            { Key = key, Title = key, Type = ModuleType.Text, Scope = ModuleScope.Builtin }, "test");
        var sourceAction = Add(source, "custom.action");
        var sourceZero = Add(source, "custom.zero");
        var sourceCatalog = new ManualChapterCatalogService(source.Factory);
        sourceCatalog.SetChapter(sourceAction.Id, ManualChapter.Action);
        sourceCatalog.SetChapter(sourceZero.Id, ManualChapter.Unclassified);
        var pack = Export(source);
        using (var zip = ZipFile.OpenRead(pack))
        using (var reader = new StreamReader(zip.GetEntry("modules/library.json")!.Open()))
        {
            var packed = ManualJson.Deserialize<List<SeedImporter.SeedModule>>(reader.ReadToEnd());
            Assert.Equal(2, packed.Single(module => module.Key == sourceAction.Key).Chapter);
            Assert.Equal(0, packed.Single(module => module.Key == sourceZero.Key).Chapter);
        }

        var target = NewSite(seeded: false);
        Add(target, "filler");
        var targetAction = Add(target, sourceAction.Key);
        var targetZero = Add(target, sourceZero.Key);
        Assert.NotEqual(sourceAction.Id, targetAction.Id);
        var targetCatalog = new ManualChapterCatalogService(target.Factory);
        targetCatalog.SetChapter(targetAction.Id, ManualChapter.Fault);
        targetCatalog.SetChapter(targetZero.Id, ManualChapter.Safety);
        var settingsBeforePreview = SettingsSnapshot(target);

        var preview = target.Packs.Preview(pack);
        Assert.Equal(2, preview.Categories.Single(category => category.Name == "模块归类").Updated);
        Assert.Equal(settingsBeforePreview, SettingsSnapshot(target));
        var actionVersion = targetAction.Version;
        var zeroVersion = targetZero.Version;
        var report = target.Packs.Import(pack, "importer");

        Assert.Equal(2, report.Categories.Single(category => category.Name == "模块归类").Updated);
        Assert.Equal(ManualChapter.Action, targetCatalog.GetChapter(targetAction));
        Assert.Equal(ManualChapter.Unclassified, targetCatalog.GetChapter(targetZero));
        Assert.Equal(actionVersion, target.Library.Get(targetAction.Id)!.Version);
        Assert.Equal(zeroVersion, target.Library.Get(targetZero.Id)!.Version);
        Assert.Equal(0, target.Packs.Import(pack, "importer").Changes);
    }

    [Fact]
    public void A_legacy_pack_without_chapters_preserves_the_target_classification()
    {
        var source = NewSite(seeded: false);
        var module = source.Library.Create(new Module
            { Key = "custom.legacy", Title = "旧包模块", Type = ModuleType.Text, Scope = ModuleScope.Builtin }, "source");
        new ManualChapterCatalogService(source.Factory).SetChapter(module.Id, ManualChapter.Action);
        var pack = Export(source);
        using (var zip = ZipFile.Open(pack, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("modules/library.json")!;
            List<SeedImporter.SeedModule> packed;
            using (var reader = new StreamReader(entry.Open())) packed = ManualJson.Deserialize<List<SeedImporter.SeedModule>>(reader.ReadToEnd());
            entry.Delete();
            foreach (var seed in packed) seed.Chapter = null;
            using var writer = new StreamWriter(zip.CreateEntry("modules/library.json").Open());
            writer.Write(ManualJson.Serialize(packed, true));
        }
        var target = NewSite(seeded: false);
        var targetModule = target.Library.Create(new Module
            { Key = module.Key, Title = module.Title, Type = module.Type, Scope = ModuleScope.Builtin }, "target");
        var catalog = new ManualChapterCatalogService(target.Factory);
        catalog.SetChapter(targetModule.Id, ManualChapter.Fault);

        Assert.Equal(0, target.Packs.Preview(pack).Categories.Single(category => category.Name == "模块归类").Updated);
        target.Packs.Import(pack, "importer");
        Assert.Equal(ManualChapter.Fault, catalog.GetChapter(targetModule));
    }

    [Fact]
    public void A_bound_chapter_conflict_preserves_classification_while_content_still_imports()
    {
        var source = NewSite(seeded: false);
        var sourceModule = source.Library.Create(new Module
        {
            Key = "custom.bound", Title = "已绑定模块", Type = ModuleType.Text, Scope = ModuleScope.Builtin,
            Blocks = [new ParagraphBlock { Text = "包中新正文" }],
        }, "source");
        new ManualChapterCatalogService(source.Factory).SetChapter(sourceModule.Id, ManualChapter.Fault);
        var pack = Export(source);
        var target = NewSite(seeded: false);
        var targetModule = target.Library.Create(new Module
        {
            Key = sourceModule.Key, Title = sourceModule.Title, Type = sourceModule.Type, Scope = ModuleScope.Builtin,
            Blocks = [new ParagraphBlock { Text = "本机旧正文" }],
        }, "target");
        var machine = new MachineService(target.Factory).Save(new Machine { Code = "PACK-BOUND", Name = "包冲突" });
        var six = new SixChapterManualService(target.Factory);
        six.SetBindings(machine.Id, [targetModule.Id], []);
        var catalog = new ManualChapterCatalogService(target.Factory);
        var version = targetModule.Version;

        var preview = target.Packs.Preview(pack);
        Assert.Equal(1, preview.Categories.Single(category => category.Name == "模块归类").Conflicts);
        Assert.Equal(ManualChapter.Action, catalog.GetChapter(targetModule));
        Assert.Equal(version, target.Library.Get(targetModule.Id)!.Version);
        var report = target.Packs.Import(pack, "importer");

        Assert.Equal(1, report.Categories.Single(category => category.Name == "模块归类").Conflicts);
        Assert.Contains(report.Notes, note => note.Contains("绑定冲突") && note.Contains("保留本机"));
        Assert.Equal(ManualChapter.Action, catalog.GetChapter(targetModule));
        Assert.Equal([targetModule.Id], six.GetBindings(machine.Id).ActionModuleIds);
        Assert.Equal(version + 1, target.Library.Get(targetModule.Id)!.Version);
        Assert.Equal("包中新正文", target.Library.Get(targetModule.Id)!.Blocks.OfType<ParagraphBlock>().Single().Text);
    }

    [Fact]
    public void Merging_keeps_history_and_never_overwrites_term_translations()
    {
        var pack = Export(NewSite(seeded: true));
        var site = NewSite(seeded: true);

        var safety = site.Library.List(new ModuleQuery()).Single(m => m.Key == "safety.basic");
        safety.Blocks = [new ParagraphBlock { Text = "本機修改過的安全說明。" }];
        site.Library.Save(safety, "local");
        var jog = site.Labels.List().Single(e => e.Label == "JOG+");
        var originalJog = jog.Description;
        jog.Description = "本機改寫的說明。";
        site.Labels.Save(jog, "local");
        var terms = site.Terms.List().Where(t => t.Translations.GetValueOrDefault("en") is { Length: > 0 }).Take(2).ToList();
        var cleared = terms[0];
        var englishOfCleared = cleared.Translations["en"];
        cleared.Translations.Remove("en");
        site.Terms.Save(cleared, "local");
        var changed = terms[1];
        changed.Translations["en"] = "local wording";
        site.Terms.Save(changed, "local");
        var robot = site.Terms.List().Single(t => t.Source == "Robot");
        robot.Aliases.Remove("ROBOT");
        site.Terms.Save(robot, "local");
        var jogTerm = site.Terms.List().Single(t => t.Source == "JOG");
        jogTerm.Aliases.Add("ROBOT");
        site.Terms.Save(jogTerm, "local");
        var template = site.Manuals.Templates().Single();

        using (var db = site.Factory.Create())
        {
            var stored = db.Templates.Single();
            stored.Nodes = stored.Nodes.Take(2).ToList();
            db.SaveChanges();
        }

        var preview = site.Packs.Preview(pack);
        Assert.Equal(2, site.Library.Get(safety.Id)!.Version);
        var report = site.Packs.Import(pack, "importer");

        Assert.Equal(preview.Changes, report.Changes);
        Assert.Equal((0, 1), (report.Categories.Single(c => c.Name == "模块").Added, report.Categories.Single(c => c.Name == "模块").Updated));
        var updated = site.Library.Get(safety.Id)!;
        Assert.Equal(3, updated.Version);
        Assert.DoesNotContain("本機修改過", updated.Blocks.OfType<ParagraphBlock>().First().Text);
        Assert.Equal("本機修改過的安全說明。", ((ParagraphBlock)site.Library.Revisions(safety.Id).Single(r => r.Version == 2).Blocks[0]).Text);

        var jogAfter = site.Labels.List().Single(e => e.Label == "JOG+");
        Assert.Equal(originalJog, jogAfter.Description);
        Assert.Equal("本機改寫的說明。", jogAfter.History.Last().Description);

        Assert.Equal(englishOfCleared, site.Terms.List().Single(t => t.Id == cleared.Id).Translations["en"]);
        Assert.Equal("local wording", site.Terms.List().Single(t => t.Id == changed.Id).Translations["en"]);
        Assert.Equal(2, report.Categories.Single(c => c.Name == "术语").Conflicts);
        Assert.Contains(report.Notes, n => n.Contains(changed.Source) && n.Contains("local wording"));
        Assert.Contains(report.Notes, n => n.Contains("ROBOT") && n.Contains("JOG"));
        Assert.DoesNotContain("ROBOT", site.Terms.List().Single(t => t.Source == "Robot").Aliases);

        Assert.Equal(1, report.Categories.Single(c => c.Name == "骨架").Conflicts);
        Assert.Equal(2, site.Manuals.Templates().Count);
        Assert.Contains(site.Manuals.Templates(), t => t.Name.StartsWith(template.Name + "（", StringComparison.Ordinal));
    }

    [Fact]
    public void A_pack_ignores_ocr_positions_when_deciding_whether_a_screen_module_changed()
    {
        var pack = Export(NewSite(seeded: true));
        var target = NewSite(seeded: false);
        target.Packs.Import(pack, "importer");

        // Simulate an OCR run on this computer: same texts, different pixel positions and scores. That is machine-specific
        // metadata, not content, so a later import of the same pack must not report a change (and must not bump a version).
        var screen = target.Library.List(new ModuleQuery { Type = ModuleType.Screen })
            .First(m => m.Blocks.OfType<ScreenBlock>().Any(b => b.Elements.Count > 0));
        var block = (ScreenBlock)screen.Blocks.First(b => b is ScreenBlock { Elements.Count: > 0 });
        var before = screen.Version;
        block.OcrTexts = [new OcrText("畫面文字", 0.42, new PixelBox(1, 2, 3, 4))];
        foreach (var element in block.Elements)
            element.Box = new PixelBox(10, 20, 30, 40);
        target.Library.Save(screen, "ocr");
        Assert.Equal(before + 1, target.Library.Get(screen.Id)!.Version);

        var report = target.Packs.Import(pack, "importer");
        Assert.Equal(0, report.Changes);
        Assert.Equal(before + 1, target.Library.Get(screen.Id)!.Version);
    }

    [Fact]
    public void A_pack_applies_module_metadata_changes_even_when_content_is_identical()
    {
        var source = NewSite(seeded: true);
        var expected = source.Library.List(new ModuleQuery()).Single(m => m.Key == "safety.basic");
        var pack = Export(source);
        var target = NewSite(seeded: true);
        using (var db = target.Factory.Create())
        {
            var changed = db.Modules.Single(m => m.Key == "safety.basic" && m.Scope == ModuleScope.Builtin);
            changed.Type = ModuleType.Spec;
            changed.SortOrder = 9876;
            changed.Notes = "本機舊的元資料";
            db.Templates.Single().Description = "本機不同的骨架說明";
            db.SaveChanges();
        }

        var preview = target.Packs.Preview(pack);
        var report = target.Packs.Import(pack, "importer");

        Assert.Equal(1, preview.Categories.Single(c => c.Name == "模块").Updated);
        Assert.Equal(1, report.Categories.Single(c => c.Name == "模块").Updated);
        Assert.Equal(1, report.Categories.Single(c => c.Name == "骨架").Conflicts);
        var actual = target.Library.List(new ModuleQuery()).Single(m => m.Key == "safety.basic");
        Assert.Equal((expected.Type, expected.SortOrder, expected.Notes), (actual.Type, actual.SortOrder, actual.Notes));
        Assert.Contains(target.Manuals.Templates(), t => t.Name.StartsWith("標準操作說明書（", StringComparison.Ordinal));
    }

    [Fact]
    public void A_pack_remaps_a_same_name_picture_instead_of_changing_existing_history()
    {
        var source = NewSite(seeded: true);
        var sourcePicture = File.ReadAllBytes(Path.Combine(source.Paths.AssetsDir, "builtin-alarm-history.jpg"));
        var pack = Export(source);
        var target = NewSite(seeded: false);
        Directory.CreateDirectory(target.Paths.AssetsDir);
        var preferred = Path.Combine(target.Paths.AssetsDir, "builtin-alarm-history.jpg");
        var existing = new byte[] { 1, 2, 3, 4, 5 };
        File.WriteAllBytes(preferred, existing);
        var remapped = AssetStore.ContentName(sourcePicture, ".jpg");

        var preview = target.Packs.Preview(pack);

        Assert.False(File.Exists(Path.Combine(target.Paths.AssetsDir, remapped)));
        Assert.Contains(preview.Notes, n => n.Contains("同名图片内容不同"));
        target.Packs.Import(pack, "importer");

        Assert.Equal(existing, File.ReadAllBytes(preferred));
        Assert.Equal(sourcePicture, File.ReadAllBytes(Path.Combine(target.Paths.AssetsDir, remapped)));
        var module = target.Library.List(new ModuleQuery()).Single(m => m.Key == "hmi.alarm-history");
        Assert.Equal(remapped, module.Blocks.OfType<ScreenBlock>().Single().Asset);
    }

    [Fact]
    public void A_failed_pack_import_removes_new_picture_files()
    {
        var pack = Export(NewSite(seeded: true));
        var target = NewSite(seeded: false);
        using (var db = target.Factory.Create())
            db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_module BEFORE INSERT ON Modules BEGIN SELECT RAISE(FAIL, 'module failed'); END;");

        Assert.Throws<DbUpdateException>(() => target.Packs.Import(pack, "importer"));

        Assert.Empty(Directory.GetFiles(target.Paths.AssetsDir));
        Assert.Empty(target.Library.List(new ModuleQuery()));
    }

    [Fact]
    public void Files_that_are_not_packs_are_refused()
    {
        var site = NewSite(seeded: false);
        var path = Path.Combine(site.Paths.Root, "other.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            zip.CreateEntry("readme.txt");
        Assert.Throws<InvalidDataException>(() => site.Packs.Preview(path));
    }

    [Fact]
    public void Releases_are_kept_exactly_as_released()
    {
        var site = NewSite(seeded: true);
        var machine = new MachineService(site.Factory).List().Single();
        var manual = site.Manuals.Load(site.Manuals.Create(machine.Id, site.Manuals.Templates().Single().Id, "{型號} 手冊", "No-1").Manual.Id)!;
        var released = site.Manuals.Render(manual).Manual;
        site.Manuals.CreateSnapshot(manual, released, "正式版 zh-TW：release.docx");
        site.Manuals.CreateSnapshot(manual, released, "匯出 zh-TW：old.docx");
        var node = ManualTree.Flatten(manual).First(n => n.ModuleId is not null && site.Library.Get(n.ModuleId.Value)!.Key == "safety.basic");
        site.Manuals.SaveNodeContent(manual, node, "後來改過的標題", [new ParagraphBlock { Text = "後來改過" }], null, "tester");

        var release = Assert.Single(site.Manuals.Releases(manual.Id));
        var restored = ManualService.ReadSnapshot(release);

        Assert.Equal("CSZR-103C 手冊", restored.Title);
        Assert.Equal(released.AllSections().Count(), restored.AllSections().Count());
        Assert.Contains(restored.AllSections(), s => s.Title == "基本安全知識");
        Assert.DoesNotContain(restored.AllSections(), s => s.Title == "後來改過的標題");
        Assert.NotEmpty(restored.AllSections().SelectMany(s => s.Blocks).OfType<ScreenBlock>().SelectMany(b => b.Elements));

        var path = Path.Combine(site.Paths.ExportsDir, "again.docx");
        Directory.CreateDirectory(site.Paths.ExportsDir);
        ManualStudio.Export.DocxExporter.Export(restored, path, new ManualStudio.Export.ExportOptions { ResolveAsset = a => site.Assets.Exists(a) ? site.Assets.GetPath(a) : null });
        using var document = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(path, false);
        Assert.Empty(new DocumentFormat.OpenXml.Validation.OpenXmlValidator().Validate(document));
        Assert.Contains("基本安全知識", document.MainDocumentPart!.Document!.Body!.InnerText);
    }

    [Fact]
    public void Machine_copies_know_the_library_version_they_came_from()
    {
        var site = NewSite(seeded: true);
        var machine = new MachineService(site.Factory).List().Single();
        var manual = site.Manuals.Load(site.Manuals.Create(machine.Id, site.Manuals.Templates().Single().Id, "M", "No").Manual.Id)!;
        var node = ManualTree.Flatten(manual).First(n => n.ModuleId is not null && site.Library.Get(n.ModuleId.Value)!.Key == "safety.basic");
        Assert.Null(site.Manuals.LibraryOrigin(node));

        site.Manuals.SaveNodeContent(manual, node, "基本安全知識（本機）", [new ParagraphBlock { Text = "改過" }], null, "tester");

        var origin = site.Manuals.LibraryOrigin(node)!;
        Assert.Equal(("safety.basic", ModuleScope.Machine, ModuleScope.Builtin), (origin.Copy.Key, origin.Copy.Scope, origin.Library.Scope));
        Assert.Equal(1, origin.BasedOn!.Version);
        var diff = TextDiff.Lines(TextDiff.ModuleLines(origin.BasedOn.Title, origin.BasedOn.Blocks), TextDiff.ModuleLines(origin.Copy.Title, origin.Copy.Blocks));
        Assert.Contains(diff, d => d is { Kind: DiffKind.Added, Text: "【標題】基本安全知識（本機）" });
        Assert.Contains(diff, d => d is { Kind: DiffKind.Added, Text: "改過" });
    }
}
