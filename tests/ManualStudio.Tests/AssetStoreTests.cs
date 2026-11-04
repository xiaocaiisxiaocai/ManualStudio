using ManualStudio.Data;

namespace ManualStudio.Tests;

/// <summary>Assets are only formats Word can embed; unsupported files are rejected before they reach the asset folder.</summary>
public sealed class AssetStoreTests : IDisposable
{
    private static readonly byte[] OnePixelPng =
        Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private readonly string _root = Directory.CreateTempSubdirectory("ms-asset-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void An_unsupported_image_format_is_rejected()
    {
        var store = new AssetStore(new AppPaths(_root));
        var path = Path.Combine(_root, "picture.webp");
        File.WriteAllBytes(path, [1, 2, 3]);

        var error = Assert.Throws<InvalidDataException>(() => store.Import(path));

        Assert.Contains("webp", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(_root, "assets")));
    }

    [Fact]
    public void A_supported_image_is_stored_by_content_hash()
    {
        var store = new AssetStore(new AppPaths(_root));
        var path = Path.Combine(_root, "picture.png");
        File.WriteAllBytes(path, OnePixelPng);

        var name = store.Import(path);

        Assert.EndsWith(".png", name, StringComparison.Ordinal);
        Assert.True(store.Exists(name));
    }

    [Fact]
    public void An_image_extension_with_wrong_content_is_rejected()
    {
        var store = new AssetStore(new AppPaths(_root));
        var path = Path.Combine(_root, "renamed.png");
        File.WriteAllText(path, "这不是图片");

        var error = Assert.Throws<InvalidDataException>(() => store.Import(path));

        Assert.Contains("内容不是有效", error.Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "assets")));
        Assert.Throws<InvalidDataException>(() => store.ImportBytes([1, 2, 3], ".png"));
    }
}
