using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Import;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public sealed class ImportWriteBoundaryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-import-write-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly AssetStore _assets;
    private readonly ImportService _imports;
    private readonly Machine _machine;
    private static readonly byte[] Picture = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAC0lEQVR42mNgQAcAAAkAAX8vBzIAAAAASUVORK5CYII=");

    public ImportWriteBoundaryTests()
    {
        _paths = new AppPaths(_root);
        _paths.EnsureCreated();
        _factory = new DataContextFactory(_paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _assets = new AssetStore(_paths);
        _imports = new ImportService(_factory, _assets, new LibraryService(_factory));
        _machine = new MachineService(_factory).Save(new Machine { Code = "NEW-100", Name = "Test" });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }

    private static ImportedDocument Preview() => StructureBuilder.Build(
        [new DocParagraph("1 圖片"), new DocImage(Picture, ".png")], "source.doc");

    private static List<ImportDecision> Decisions(ImportedDocument document, ImportAction action = ImportAction.ImportAsMachine) =>
        document.AllSections().Select(section => new ImportDecision(section, action, null)).ToList();

    private void RejectManualWrites()
    {
        using var db = _factory.Create();
        db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_import BEFORE INSERT ON Manuals BEGIN SELECT RAISE(ABORT, 'import rejected'); END;");
    }

    [Fact]
    public void Failed_database_import_removes_only_its_new_assets_and_can_retry_the_same_preview()
    {
        var preview = Preview();
        var sourceAsset = Assert.IsType<ImageBlock>(preview.Sections.Single().Blocks.Single()).Asset;
        RejectManualWrites();

        Assert.Throws<DbUpdateException>(() => _imports.CreateManual(preview, _machine.Id, "Manual", "1", Decisions(preview), false, null));

        Assert.Empty(Directory.GetFiles(_paths.AssetsDir));
        using (var db = _factory.Create())
        {
            Assert.Empty(db.Manuals);
            Assert.Empty(db.Modules);
            Assert.Empty(db.ModuleRevisions);
            db.Database.ExecuteSqlRaw("DROP TRIGGER reject_import;");
        }
        Assert.Equal(sourceAsset, ((ImageBlock)preview.Sections.Single().Blocks.Single()).Asset);

        var imported = _imports.CreateManual(preview, _machine.Id, "Manual", "1", Decisions(preview), false, null);
        var module = new LibraryService(_factory).Get(imported.Manual.Nodes.Single().ModuleId!.Value)!;
        var storedAsset = ((ImageBlock)module.Blocks.Single()).Asset;
        Assert.True(_assets.HasContent(storedAsset, Picture));
        Assert.Equal(sourceAsset, ((ImageBlock)preview.Sections.Single().Blocks.Single()).Asset);
    }

    [Fact]
    public void Failed_import_does_not_delete_preexisting_shared_picture()
    {
        var name = _assets.ImportBytes(Picture, ".png");
        var preview = Preview();
        RejectManualWrites();
        Assert.Throws<DbUpdateException>(() => _imports.CreateManual(preview, _machine.Id, "Manual", "1", Decisions(preview), false, null));
        Assert.True(_assets.HasContent(name, Picture));
        Assert.Single(Directory.GetFiles(_paths.AssetsDir));
    }

    [Fact]
    public void Skipped_pictures_are_not_persisted()
    {
        var preview = Preview();
        var result = _imports.CreateManual(preview, _machine.Id, "Manual", "1", Decisions(preview, ImportAction.Skip), false, null);
        Assert.Empty(Directory.GetFiles(_paths.AssetsDir));
        Assert.Empty(result.Manual.Nodes);
    }

    [Fact]
    public void Unknown_mapping_variables_are_refused_before_writing()
    {
        var preview = StructureBuilder.Build([new DocParagraph("1 OLD-100 規格"), new DocParagraph("說明")], "source.doc");
        Assert.Throws<InvalidOperationException>(() => _imports.CreateManual(preview, _machine.Id, "Manual", "1",
            Decisions(preview), false, null, new Dictionary<string, string> { ["OLD-100"] = "{未定義型號}" }));
        using var db = _factory.Create();
        Assert.Empty(db.Manuals);
        Assert.Empty(db.Modules);
    }
}
