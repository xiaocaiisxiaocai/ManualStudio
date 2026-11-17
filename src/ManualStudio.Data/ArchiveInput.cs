using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace ManualStudio.Data;

/// <summary>Budgets apply to expanded bytes, both before opening entries and while reading them.</summary>
internal static class ArchiveInput
{
    internal const long MiB = 1024L * 1024;
    internal const long AssetLimit = 64 * MiB;
    internal const long PackJsonLimit = 32 * MiB;
    internal const long PackLimit = 256 * MiB;
    internal const long BackupJsonLimit = 16 * MiB;
    internal const long DatabaseLimit = 8 * 1024 * MiB;
    internal const long BackupLimit = 16 * 1024 * MiB;
    internal const int EntryLimit = 20000;

    internal static long PackEntryLimit(string name) => name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
        ? PackJsonLimit : AssetLimit;

    internal static long BackupEntryLimit(string name) => name switch
    {
        "manualstudio.db" => DatabaseLimit,
        "backup.json" or "manifest.json" => BackupJsonLimit,
        _ when name.StartsWith("workflow/", StringComparison.Ordinal) => 256 * MiB,
        _ => AssetLimit,
    };

    internal static void Validate(ZipArchive archive, long totalLimit, Func<string, long> entryLimit)
    {
        if (archive.Entries.Count > EntryLimit)
            throw new InvalidDataException("压缩包条目过多，已拒绝读取。");
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            var limit = entryLimit(entry.FullName);
            if (entry.Length < 0 || entry.Length > limit)
                throw new InvalidDataException($"压缩包文件「{entry.FullName}」解压后超过 {limit / MiB:N0} MB 上限。");
            if (entry.Length > totalLimit - total)
                throw new InvalidDataException($"压缩包解压后总大小超过 {totalLimit / MiB:N0} MB 上限。");
            total += entry.Length;
        }
    }

    internal static string ReadText(ZipArchiveEntry entry, long limit) =>
        Encoding.UTF8.GetString(ReadBytes(entry, limit)).TrimStart('\uFEFF');

    internal static byte[] ReadBytes(ZipArchiveEntry entry, long limit)
    {
        using var memory = new MemoryStream();
        Copy(entry, memory, limit);
        return memory.ToArray();
    }

    /// <summary>Copies without buffering the entry and returns the hash of exactly the extracted bytes.</summary>
    internal static string Copy(ZipArchiveEntry entry, Stream output, long limit)
    {
        if (entry.Length < 0 || entry.Length > limit)
            throw new InvalidDataException($"压缩包文件「{entry.FullName}」超过读取上限。");
        using var input = entry.Open();
        return CopyExpanded(input, output, entry.Length, limit, entry.FullName);
    }

    /// <summary>
    /// Bounds the bytes exposed by a decoder. Some ZipArchive versions already limit their entry stream to the
    /// directory length; keep this independent guard for any decoder that exposes more, without writing excess bytes.
    /// </summary>
    internal static string CopyExpanded(Stream input, Stream output, long declaredLength, long limit, string name)
    {
        if (declaredLength < 0 || declaredLength > limit)
            throw new InvalidDataException($"压缩包文件「{name}」超过读取上限。");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            // Also reject streams that expand beyond their advertised length, before writing the excess.
            if (read > limit - total || read > declaredLength - total)
                throw new InvalidDataException($"压缩包文件「{name}」实际解压大小超过声明长度或读取上限。");
            output.Write(buffer, 0, read);
            sha.AppendData(buffer, 0, read);
            total += read;
        }
        if (total != declaredLength)
            throw new InvalidDataException($"压缩包文件「{name}」实际解压长度不一致。");
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    internal static void Extract(ZipArchiveEntry entry, string path, long limit)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        Copy(entry, output, limit);
    }
}
