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
        Log.LogInformation("读取 Word：{File}（{Size:N0} 字节）", Path.GetFileName(path), new FileInfo(path).Length);
        if (extension == ".docx")
            return DocxReader.Read(path);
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
                    return DocxReader.Read(converted);
            }
            finally
            {
                Directory.Delete(output, recursive: true);
            }
            Log.LogError(ex, "无法读取 .doc：{File}", Path.GetFileName(path));
            throw new InvalidDataException($"无法读取此 .doc 文件（{ex.Message}）。请在 Word 中另存为 .docx 后再导入。", ex);
        }
    }

    private static bool IsRecoverableParseFailure(Exception exception) => exception is
        InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException or EndOfStreamException;
}
