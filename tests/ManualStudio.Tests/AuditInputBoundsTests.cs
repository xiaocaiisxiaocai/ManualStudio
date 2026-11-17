using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using ManualStudio.Core.Json;
using ManualStudio.Data;
using ManualStudio.Data.Seed;

namespace ManualStudio.Tests;

public sealed class AuditInputBoundsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-audit-bounds-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("assets/picture.png", 65)]
    [InlineData("modules/library.json", 33)]
    public void Pack_preview_rejects_oversized_entries_before_loading_content_or_touching_database(string entryName, uint megabytes)
    {
        var zip = TinyArchive((entryName, new byte[] { 1 }));
        DeclareLength(zip, entryName, megabytes * 1024 * 1024);
        var paths = new AppPaths(Path.Combine(_root, "untouched"));
        var packs = new LibraryPackService(new DataContextFactory(paths), new AssetStore(paths), "test");

        Assert.Throws<InvalidDataException>(() => packs.Preview(zip));
        Assert.False(Directory.Exists(paths.Root));
    }

    [Fact]
    public void Pack_preview_rejects_total_expansion_even_when_every_image_is_within_limit()
    {
        var names = Enumerable.Range(0, 5).Select(i => $"assets/{i}.png").ToArray();
        var zip = TinyArchive(names.Select(n => (n, new byte[] { 1 })).ToArray());
        foreach (var name in names) DeclareLength(zip, name, 64 * 1024 * 1024);
        var paths = new AppPaths(Path.Combine(_root, "untouched"));
        var packs = new LibraryPackService(new DataContextFactory(paths), new AssetStore(paths), "test");

        var error = Assert.Throws<InvalidDataException>(() => packs.Preview(zip));
        Assert.Contains("总大小", error.Message);
        Assert.False(Directory.Exists(paths.Root));
    }

    [Theory]
    [InlineData("backup.json", 17)]
    [InlineData("manifest.json", 17)]
    [InlineData("assets/picture.png", 65)]
    public void Restore_refuses_oversized_backup_before_staging_or_replacing_existing_data(string entryName, uint megabytes)
    {
        var zip = TinyArchive((entryName, new byte[] { 1 }));
        DeclareLength(zip, entryName, megabytes * 1024 * 1024);
        var paths = new AppPaths(Path.Combine(_root, "existing"));
        Directory.CreateDirectory(paths.Root);
        var original = new byte[] { 1, 2, 3 };
        File.WriteAllBytes(paths.DatabasePath, original);
        var backups = new BackupService(paths, new DataContextFactory(paths), "test");

        Assert.Throws<InvalidDataException>(() => backups.Restore(zip));
        Assert.Equal(original, File.ReadAllBytes(paths.DatabasePath));
        Assert.Empty(Directory.GetDirectories(paths.Root));
        Assert.Single(Directory.GetFiles(paths.Root));
    }

    [Fact]
    public void Backup_inspection_accepts_a_multi_gigabyte_database_without_loading_it()
    {
        var info = new BackupInfo(2, "test", DateTime.UtcNow, null, 1, 0, 0, 0, false);
        var zip = TinyArchive(("backup.json", Encoding.UTF8.GetBytes(ManualJson.Serialize(info))),
            ("manualstudio.db", new byte[] { 1 }));
        DeclareLength(zip, "manualstudio.db", 3U * 1024 * 1024 * 1024);
        var paths = new AppPaths(Path.Combine(_root, "untouched"));

        var inspected = new BackupService(paths, new DataContextFactory(paths), "test").Inspect(zip);

        Assert.Equal(info, inspected);
        Assert.False(Directory.Exists(paths.Root));
    }

    [Fact]
    public void Zip_entry_output_stays_within_the_small_directory_length()
    {
        var zip = TinyArchive(("content.json", Enumerable.Repeat((byte)'x', 4096).ToArray()));
        DeclareLength(zip, "content.json", 8);
        using var archive = ZipFile.OpenRead(zip);
        using var output = new MemoryStream();

        // .NET 10's entry stream exposes only the declared eight bytes, even though the compressed payload holds
        // 4096. Assert the effective resource boundary here; exercise an overproducing decoder separately below.
        ArchiveInput.Copy(archive.GetEntry("content.json")!, output, 100);
        Assert.Equal(Enumerable.Repeat((byte)'x', 8).ToArray(), output.ToArray());
    }

    [Fact]
    public void Decoder_output_beyond_the_claim_is_rejected_before_writing_excess_bytes()
    {
        using var input = new MemoryStream(Enumerable.Repeat((byte)'x', 4096).ToArray());
        using var output = new MemoryStream();

        var error = Assert.Throws<InvalidDataException>(() =>
            ArchiveInput.CopyExpanded(input, output, declaredLength: 8, limit: 100, name: "content.json"));

        Assert.Contains("实际解压大小超过", error.Message);
        Assert.True(input.Position > 8); // The decoder actually exposed too much; this is not a metadata-only rejection.
        Assert.Equal(0, output.Length);
    }

    private string TinyArchive(params (string Name, byte[] Bytes)[] files)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, bytes) in files)
        {
            using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            stream.Write(bytes);
        }
        return path;
    }

    // Change only central-directory metadata: all fixtures stay a few KB and never allocate their advertised sizes.
    private static void DeclareLength(string path, string name, uint length)
    {
        var bytes = File.ReadAllBytes(path);
        for (var offset = 0; offset <= bytes.Length - 46; offset++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset)) != 0x02014b50) continue;
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 28));
            if (offset + 46 + nameLength > bytes.Length) continue;
            if (Encoding.UTF8.GetString(bytes, offset + 46, nameLength) != name) continue;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 24), length);
            File.WriteAllBytes(path, bytes);
            return;
        }
        throw new InvalidOperationException("ZIP entry not found in test fixture.");
    }
}
