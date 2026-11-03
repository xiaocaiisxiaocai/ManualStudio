using System.Security.Cryptography;

namespace ManualStudio.Data;

/// <summary>Images referenced by blocks. Imported files are named by content hash, so the same picture is stored once.</summary>
public sealed class AssetStore(AppPaths paths)
{
    public string GetPath(string asset) => Path.Combine(paths.AssetsDir, Path.GetFileName(asset));

    public bool Exists(string? asset) => !string.IsNullOrWhiteSpace(asset) && File.Exists(GetPath(asset));

    public string Import(string sourceFile)
    {
        using var stream = File.OpenRead(sourceFile);
        var hash = Convert.ToHexStringLower(SHA256.HashData(stream))[..20];
        var name = hash + Path.GetExtension(sourceFile).ToLowerInvariant();
        var target = GetPath(name);
        if (!File.Exists(target))
        {
            Directory.CreateDirectory(paths.AssetsDir);
            File.Copy(sourceFile, target);
        }
        return name;
    }

    /// <summary>Stores image bytes (e.g. pictures extracted from an imported document) and returns the asset name.</summary>
    public string ImportBytes(byte[] data, string extension)
    {
        var name = ContentName(data, extension);
        var target = GetPath(name);
        if (!File.Exists(target))
        {
            Directory.CreateDirectory(paths.AssetsDir);
            File.WriteAllBytes(target, data);
        }
        return name;
    }

    public static string ContentName(byte[] data, string extension) =>
        Convert.ToHexStringLower(SHA256.HashData(data))[..20] + extension.ToLowerInvariant();

    public bool HasContent(string name, byte[] data)
    {
        var path = GetPath(name);
        if (!File.Exists(path) || new FileInfo(path).Length != data.Length)
            return false;
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream).SequenceEqual(SHA256.HashData(data));
    }

    /// <summary>Stores bytes under a preferred name; conflicting existing content gets a content-derived name.</summary>
    public string ImportBytesAs(byte[] data, string name)
    {
        name = Path.GetFileName(name);
        var target = GetPath(name);
        if (File.Exists(target))
            return HasContent(name, data) ? name : ImportBytes(data, Path.GetExtension(name));
        Directory.CreateDirectory(paths.AssetsDir);
        File.WriteAllBytes(target, data);
        return name;
    }

    /// <summary>Copies a file under a fixed name (used for builtin seed images); keeps an existing file.</summary>
    public void ImportAs(string sourceFile, string name)
    {
        var target = GetPath(name);
        if (File.Exists(target))
            return;
        Directory.CreateDirectory(paths.AssetsDir);
        File.Copy(sourceFile, target);
    }
}
