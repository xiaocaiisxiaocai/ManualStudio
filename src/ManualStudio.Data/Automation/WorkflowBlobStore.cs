using ManualStudio.Automation.Contracts.Common;

namespace ManualStudio.Data.Automation;

/// <summary>Content-addressed durable blobs under the data root, used for manifests and prepared artifacts.</summary>
public sealed class WorkflowBlobStore(AppPaths paths)
{
    public async Task<(string Hash, string RelativePath)> PutBytesAsync(string category, byte[] bytes,
        string extension, CancellationToken ct = default)
    {
        ValidateCategory(category);
        var hash = ByteHash.Sha256Hex(bytes);
        var safeExtension = extension.StartsWith('.') ? extension : "." + extension;
        var relative = Path.Combine("workflow", "blobs", category, hash[..2], hash + safeExtension.ToLowerInvariant());
        var full = FullPath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (!File.Exists(full))
        {
            var temp = full + "." + Guid.NewGuid().ToString("N") + ".part";
            await File.WriteAllBytesAsync(temp, bytes, ct);
            try
            {
                File.Move(temp, full);
            }
            catch (IOException) when (File.Exists(full))
            {
                File.Delete(temp);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
        else if (ByteHash.Sha256File(full) != hash)
        {
            throw new InvalidDataException("内容寻址 blob 已损坏，哈希不一致。");
        }
        return (hash, relative);
    }

    public async Task<string> PutJsonAsync(string category, string json, CancellationToken ct = default) =>
        (await PutBytesAsync(category, System.Text.Encoding.UTF8.GetBytes(json), ".json", ct)).Hash;

    public async Task<string?> ReadJsonAsync(string category, string hash, CancellationToken ct = default)
    {
        ValidateCategory(category);
        var full = FullPath(Path.Combine("workflow", "blobs", category, hash[..2], hash + ".json"));
        return File.Exists(full) ? await File.ReadAllTextAsync(full, ct) : null;
    }

    public string FullPath(string relative)
    {
        var root = Path.GetFullPath(paths.Root);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("blob 路径越出数据根目录。");
        return full;
    }

    private static void ValidateCategory(string category)
    {
        if (category.Length == 0 || category.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("blob 类别只能包含字母、数字、连字符和下划线。", nameof(category));
    }
}
