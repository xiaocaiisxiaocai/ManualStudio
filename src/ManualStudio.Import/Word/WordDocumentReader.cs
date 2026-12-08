using System.IO.Compression;
using DocumentFormat.OpenXml.Packaging;
using ManualStudio.Core;
using ManualStudio.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Import.Word;

/// <summary>Entry point for reading .doc/.docx. A .doc that the built-in reader cannot parse is converted with LibreOffice when installed.</summary>
public static class WordDocumentReader
{
    private static readonly ILogger Log = AppLog.For("Word");

    public static IReadOnlyList<DocElement> Read(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var info = new FileInfo(path);
        // A damaged or malicious package can claim arbitrary sizes internally; bound the outer file first.
        if (info.Length > 300L * 1024 * 1024)
            throw new InvalidDataException($"文件超过 300 MB（{info.Length / 1024 / 1024:N0} MB），请先压缩或拆分后再导入。");
        Log.LogInformation("读取 Word：{File}（{Size:N0} 字节）", Path.GetFileName(path), info.Length);
        if (extension == ".docx")
        {
            try
            {
                ValidatePackage(path);
                return DocxReader.Read(path);
            }
            catch (Exception ex) when (ex is OpenXmlPackageException or FileFormatException or ArgumentException
                or IndexOutOfRangeException or OverflowException or EndOfStreamException or InvalidDataException)
            {
                Log.LogError(ex, "无法读取 .docx：{File}", Path.GetFileName(path));
                throw new InvalidDataException(
                    $"无法读取此 .docx 文件（{ex.Message}）。请在 Word 中打开后另存为新的 .docx，再导入。", ex);
            }
        }
        if (extension != ".doc")
            throw new InvalidDataException("只支持 .doc 或 .docx 文件。");

        try
        {
            return WordBinaryReader.Read(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (IsRecoverableParseFailure(ex))
        {
            Log.LogWarning(ex, "内建 .doc 解析失败，改用 LibreOffice 转换：{File}", Path.GetFileName(path));
            var output = Directory.CreateTempSubdirectory("ms-convert-").FullName;
            try
            {
                if (LibreOffice.Convert(path, "docx", output) is { } converted)
                {
                    ValidatePackage(converted);
                    return DocxReader.Read(converted);
                }
            }
            finally
            {
                // A leftover soffice handle must not replace the real parse error with an IOException.
                try
                {
                    Directory.Delete(output, recursive: true);
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    Log.LogWarning(cleanup, "清理 LibreOffice 临时目录失败：{Folder}", output);
                }
            }
            Log.LogError(ex, "无法读取 .doc：{File}", Path.GetFileName(path));
            throw new InvalidDataException($"无法读取此 .doc 文件（{ex.Message}）。请在 Word 中另存为 .docx 后再导入。", ex);
        }
    }

    private const long MaxExpandedBytes = 1024L * 1024 * 1024;
    private const int MaxPackageEntries = 20_000;

    /// <summary>
    /// A 300 MB .docx can expand to gigabytes. The SDK reads parts into memory, so the outer size limit alone does not
    /// bound memory; check the archive directory before handing it to the parser.
    /// </summary>
    internal static void ValidatePackage(string path, long maxExpandedBytes = MaxExpandedBytes, int maxPackageEntries = MaxPackageEntries)
    {
        using var archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count > maxPackageEntries)
            throw new InvalidDataException(
                $"压缩包包含 {archive.Entries.Count:N0} 个条目，超过 {maxPackageEntries:N0} 个上限，文件可能已损坏。");
        long total = 0;
        var buffer = new byte[16 * 1024];
        foreach (var entry in archive.Entries)
        {
            if (entry.Length > maxExpandedBytes - total)
                throw new InvalidDataException(
                    $"压缩包解压后超过 {maxExpandedBytes / 1024 / 1024:N0} MB，文件可能已损坏或为压缩炸弹。");
            // Verify actual decompressed stream length as well as central-directory headers to block spoofed zip bombs.
            if (string.IsNullOrEmpty(entry.Name))
                continue;
            using var stream = entry.Open();
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxExpandedBytes)
                    throw new InvalidDataException(
                        $"压缩包解压后超过 {maxExpandedBytes / 1024 / 1024:N0} MB，文件可能已损坏或为压缩炸弹。");
            }
        }
    }

    private static bool IsRecoverableParseFailure(Exception exception) => exception is
        InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException or EndOfStreamException;
}
