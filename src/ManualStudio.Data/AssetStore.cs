using System.Security.Cryptography;
using ManualStudio.Export;

namespace ManualStudio.Data;

/// <summary>Images referenced by blocks. Imported files are named by content hash, so the same picture is stored once.</summary>
public sealed class AssetStore(AppPaths paths)
{
    /// <summary>Formats Word and the exporter can actually embed; anything else is rejected at the door.</summary>
    private static readonly HashSet<string> AllowedExtensions =
        new([".png", ".jpg", ".jpeg", ".bmp", ".gif"], StringComparer.OrdinalIgnoreCase);

    private const long MaxAssetBytes = ArchiveInput.AssetLimit;

    internal string DataRoot => paths.Root;

    public string GetPath(string asset) => Path.Combine(paths.AssetsDir, Path.GetFileName(asset));

    public bool Exists(string? asset) => !string.IsNullOrWhiteSpace(asset) && File.Exists(GetPath(asset));

    public string Import(string sourceFile)
    {
        // One handle keeps the validated bytes, hash and stored content from referring to different file revisions.
        using var stream = File.OpenRead(sourceFile);
        Span<byte> header = stackalloc byte[8];
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        Validate(sourceFile, stream.Length, header[..read]);
        stream.Position = 0;
        var data = new byte[checked((int)stream.Length)];
        stream.ReadExactly(data);
        return ImportBytes(data, Path.GetExtension(sourceFile));
    }

    /// <summary>Stores image bytes (e.g. pictures extracted from an imported document) and returns the asset name.</summary>
    public string ImportBytes(byte[] data, string extension)
    {
        Validate(extension, data.Length, data.AsSpan(0, Math.Min(8, data.Length)));
        data = ImageNormalizer.NormalizeForStorage(data, extension);
        var name = ContentName(data, extension);
        var target = GetPath(name);
        // A prior interrupted write may have left a truncated file under the right hash name.
        if (!HasContent(name, data))
            WriteAtomically(target, stream => stream.Write(data), overwrite: true);
        else
            Touch(target);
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
        Validate(name, data.Length, data.AsSpan(0, Math.Min(8, data.Length)));
        data = ImageNormalizer.NormalizeForStorage(data, Path.GetExtension(name));
        name = Path.GetFileName(name);
        var target = GetPath(name);
        if (File.Exists(target))
        {
            if (HasContent(name, data))
            {
                Touch(target);
                return name;
            }
            return ImportBytes(data, Path.GetExtension(name));
        }
        if (WriteAtomically(target, stream => stream.Write(data), overwrite: false))
            return name;
        if (HasContent(name, data))
        {
            Touch(target);
            return name;
        }
        return ImportBytes(data, Path.GetExtension(name));
    }

    /// <summary>Refreshes LastWriteTimeUtc when reusing an existing file so a manual cleanup grace window still protects unsaved edits.</summary>
    internal static void Touch(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Copies a file under a fixed name (used for builtin seed images); keeps an existing file.</summary>
    public void ImportAs(string sourceFile, string name)
    {
        var target = GetPath(name);
        if (File.Exists(target))
            return;
        using var source = File.OpenRead(sourceFile);
        WriteAtomically(target, stream => source.CopyTo(stream), overwrite: false);
    }

    /// <summary>Only a complete, flushed file can acquire an asset name. A failed write/promotion preserves the old file.</summary>
    internal static bool WriteAtomically(string target, Action<Stream> write, bool overwrite)
    {
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".asset-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            try
            {
                File.Move(temporary, target, overwrite);
                return true;
            }
            catch (IOException) when (!overwrite && File.Exists(target))
            {
                return false;
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    /// <summary>Validates raw image bytes and filename/extension before saving into the asset directory.</summary>
    internal static void ValidateBytes(string nameOrExtension, byte[] data) =>
        Validate(nameOrExtension, data.Length, data.AsSpan(0, Math.Min(8, data.Length)));

    /// <summary>
    /// Keeps the asset folder to formats Word can embed. Imported documents can carry arbitrary bytes with an image
    /// extension; a 500 MB file or a WebP would otherwise be accepted and only fail much later during export.
    /// </summary>
    private static void Validate(string nameOrPath, long length, ReadOnlySpan<byte> header)
    {
        var extension = Path.GetExtension(nameOrPath);
        if (!AllowedExtensions.Contains(extension))
            throw new InvalidDataException(
                $"不支持的图片格式：{extension}。支持 {string.Join("、", AllowedExtensions)}。");
        if (length > MaxAssetBytes)
            throw new InvalidDataException($"图片超过 {MaxAssetBytes / 1024 / 1024} MB，请先压缩后再导入。");
        // The extension is user/docx-controlled; a text file renamed to .png used to reach the asset folder and only fail
        // during export. The header is cheap to check and catches the common mistake immediately.
        if (!header.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
            && !header.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])
            && !header.StartsWith("GIF87a"u8)
            && !header.StartsWith("GIF89a"u8)
            && !header.StartsWith("BM"u8))
            throw new InvalidDataException(
                $"「{Path.GetFileName(nameOrPath)}」的内容不是有效的 PNG/JPEG/BMP/GIF 图片。");
    }
}
