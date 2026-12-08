using System.Diagnostics;
using ManualStudio.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Core;

/// <summary>Optional LibreOffice install: converts old .doc files the built-in reader cannot parse, when present.</summary>
public static class LibreOffice
{
    private static readonly ILogger Log = AppLog.For("LibreOffice");

    public static string? Find()
    {
        var candidates = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        }.Where(p => p.Length > 0).Select(p => Path.Combine(p, "LibreOffice", "program", "soffice.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Converts a file (e.g. to "docx") into <paramref name="outputDirectory"/>; returns the new file or null.</summary>
    public static string? Convert(string input, string format, string outputDirectory)
    {
        if (Find() is not { } soffice)
        {
            Log.LogInformation("没有安装 LibreOffice，无法把 {File} 转为 {Format}", Path.GetFileName(input), format);
            return null;
        }
        Directory.CreateDirectory(outputDirectory);
        var profileDir = Path.Combine(Path.GetTempPath(), "ManualStudio", "lo-profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profileDir);
        var profileUri = new Uri(profileDir).AbsoluteUri;
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var process = Process.Start(new ProcessStartInfo(soffice)
            {
                ArgumentList = { $"-env:UserInstallation={profileUri}", "--headless", "--convert-to", format, "--outdir", outputDirectory, input },
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            if (process is null)
            {
                Log.LogWarning("无法启动 LibreOffice：{Path}", soffice);
                return null;
            }
            if (!process.WaitForExit(TimeSpan.FromMinutes(3)))
            {
                Log.LogWarning("LibreOffice 转换超过 3 分钟，已终止：{File} → {Format}", Path.GetFileName(input), format);
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
                catch (InvalidOperationException)
                {
                }
                return null;
            }
            var expected = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(input) + "." + format);
            if (!File.Exists(expected))
            {
                Log.LogWarning("LibreOffice 没有生成文件：{File} → {Format}，退出码 {ExitCode}", Path.GetFileName(input), format, process.ExitCode);
                return null;
            }
            Log.LogInformation("LibreOffice 已把 {File} 转为 {Format}，{Ms} ms", Path.GetFileName(input), format, AppLog.Since(started));
            return expected;
        }
        finally
        {
            try
            {
                if (Directory.Exists(profileDir))
                    Directory.Delete(profileDir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
