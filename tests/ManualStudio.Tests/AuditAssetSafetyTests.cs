using System.IO.Compression;
using ManualStudio.Core.Content;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Tests;

public sealed class AuditAssetSafetyTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
    private readonly string _root = Directory.CreateTempSubdirectory("ms-audit-assets-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reimport_repairs_a_truncated_content_addressed_asset(bool fromFile)
    {
        var store = new AssetStore(new AppPaths(_root));
        var name = store.ImportBytes(Png, ".png");
        File.WriteAllBytes(store.GetPath(name), Png[..8]);
        var source = Path.Combine(_root, "source.png");
        File.WriteAllBytes(source, Png);

        Assert.Equal(name, fromFile ? store.Import(source) : store.ImportBytes(Png, ".png"));

        Assert.Equal(Png, File.ReadAllBytes(store.GetPath(name)));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "assets"), ".asset-*.tmp"));
    }

    [Fact]
    public void Failed_partial_write_preserves_previous_asset_and_removes_only_its_temporary_file()
    {
        var target = Path.Combine(_root, "existing.png");
        File.WriteAllBytes(target, Png);
        Assert.Throws<IOException>(() => AssetStore.WriteAtomically(target, output =>
        {
            output.Write(Png.AsSpan(0, 8));
            throw new IOException("injected disk failure");
        }, overwrite: true));

        Assert.Equal(Png, File.ReadAllBytes(target));
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public void Preferred_name_conflict_keeps_existing_file_and_repairs_damaged_hash_copy()
    {
        var store = new AssetStore(new AppPaths(_root));
        var old = Png.Concat(new byte[] { 1 }).ToArray();
        store.ImportBytesAs(old, "button.png");
        var hashName = store.ImportBytes(Png, ".png");
        File.WriteAllBytes(store.GetPath(hashName), Png[..8]);

        Assert.Equal(hashName, store.ImportBytesAs(Png, "button.png"));

        Assert.Equal(old, File.ReadAllBytes(store.GetPath("button.png")));
        Assert.Equal(Png, File.ReadAllBytes(store.GetPath(hashName)));
    }

    [Fact]
    public void Reimport_of_healthy_asset_does_not_replace_an_open_file()
    {
        var store = new AssetStore(new AppPaths(_root));
        var name = store.ImportBytes(Png, ".png");
        // Read sharing allows the integrity check but denies replacement on Windows.
        using var reader = new FileStream(store.GetPath(name), FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Equal(name, store.ImportBytes(Png, ".png"));
        Assert.Equal(Png.Length, reader.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Library_pack_carries_element_art_and_remaps_conflicts_even_without_whole_screen(bool withScreen)
    {
        var source = Site("source");
        var target = Site("target");
        source.Assets.ImportBytesAs(Png, "button.png");
        if (withScreen) source.Assets.ImportBytesAs(Png, "screen.png");
        source.Library.Create(new Module
        {
            Key = "screen.art", Title = "畫面", Type = ModuleType.Screen, Scope = ModuleScope.Builtin,
            Blocks = [new ScreenBlock
            {
                Asset = withScreen ? "screen.png" : null,
                Elements = [new ScreenElement { Label = "開始", Description = "開始動作。", ImageAsset = "button.png" }],
            }],
        }, "test");
        var old = Png.Concat(new byte[] { 1 }).ToArray();
        target.Assets.ImportBytesAs(old, "button.png");
        var existing = target.Library.Create(new Module
        {
            Key = "existing.art", Title = "舊畫面", Type = ModuleType.Screen, Scope = ModuleScope.Builtin,
            Blocks = [new ScreenBlock { Elements = [new ScreenElement { Label = "舊按鈕", ImageAsset = "button.png" }] }],
        }, "test");
        var package = Path.Combine(_root, "art.zip");
        source.Packs.Export(package, "test");
        using (var zip = ZipFile.OpenRead(package))
            Assert.NotNull(zip.GetEntry("assets/button.png"));

        var expectedName = AssetStore.ContentName(Png, ".png");
        target.Packs.Preview(package);
        Assert.False(target.Assets.Exists(expectedName));
        target.Packs.Import(package, "test");

        var imported = target.Library.List(new ModuleQuery()).Single(m => m.Key == "screen.art");
        var element = Assert.Single(Assert.Single(imported.Blocks.OfType<ScreenBlock>()).Elements);
        Assert.Equal(expectedName, element.ImageAsset);
        Assert.Equal(Png, File.ReadAllBytes(target.Assets.GetPath(element.ImageAsset!)));
        Assert.Equal(old, File.ReadAllBytes(target.Assets.GetPath("button.png")));
        var historical = target.Library.Revisions(existing.Id).Single().Blocks.OfType<ScreenBlock>().Single();
        Assert.Equal("button.png", Assert.Single(historical.Elements).ImageAsset);
        Assert.Equal(0, target.Packs.Import(package, "test").Changes);
    }

    private (AssetStore Assets, LibraryService Library, LibraryPackService Packs) Site(string name)
    {
        var paths = new AppPaths(Path.Combine(_root, name));
        paths.EnsureCreated();
        var factory = new DataContextFactory(paths);
        using (var db = factory.Create()) db.Database.Migrate();
        var assets = new AssetStore(paths);
        return (assets, new LibraryService(factory), new LibraryPackService(factory, assets, "test"));
    }
}
