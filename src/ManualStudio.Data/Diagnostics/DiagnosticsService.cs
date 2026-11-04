using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using ManualStudio.Core;
using ManualStudio.Data.Services;
using Microsoft.EntityFrameworkCore;

namespace ManualStudio.Data.Diagnostics;

/// <summary>
/// Environment summary and the diagnostics package: a zip with recent logs, AI transcripts and settings (secrets removed)
/// that a user can send to whoever maintains the software.
/// </summary>
public sealed class DiagnosticsService(AppPaths paths, DataContextFactory factory, string appVersion)
{
    public const int LogDays = 7;
    public const int AiDays = 3;

    public string AppVersion => appVersion;

    /// <summary>Settings whose values are never written anywhere.</summary>
    private static bool IsSecret(string key) => key == AiSettingKeys.ApiKey || key.Contains("secret", StringComparison.OrdinalIgnoreCase)
        || key.Contains("password", StringComparison.OrdinalIgnoreCase) || key.Contains("credential", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith(".key", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Settings of removed features. Their values are dead configuration, and the old service-account row held an
    /// absolute path that reveals the Windows user name, so nothing of them is exported.
    /// </summary>
    private static bool IsObsolete(string key) =>
        key.StartsWith("google.", StringComparison.OrdinalIgnoreCase) && key != TranslationSettingKeys.Proxy;

    /// <summary>
    /// The value as the diagnostics package may show it: secrets stay out, obsolete settings stay out, and a
    /// proxy/endpoint URL loses its credentials and query string.
    /// </summary>
    private static string Redacted(string key, string value)
    {
        // Obsolete first: an old google.credentials row is both obsolete and secret-looking, and "obsolete" is the
        // message that explains why it is gone.
        if (IsObsolete(key))
            return "（已废弃，不导出）";
        if (IsSecret(key))
            return "（已设置，不导出）";
        if (key is TranslationSettingKeys.Proxy or TranslationSettingKeys.Endpoint or AiSettingKeys.Endpoint)
            return AiTranscriptRecorder.SafeEndpoint(value);
        return value.Replace('\n', '、');
    }

    /// <summary>Version, system, data folder and database state, one item per line.</summary>
    public IReadOnlyList<string> Describe()
    {
        var lines = new List<string>
        {
            $"ManualStudio {appVersion}",
            $"系统：{RuntimeInformation.OSDescription}（{RuntimeInformation.OSArchitecture}），.NET {Environment.Version}，区域 {CultureInfo.CurrentCulture.Name}",
            $"数据文件夹：{paths.Root}",
            $"LibreOffice（读取个别旧 .doc 时备用，可不装）：{LibreOffice.Find() ?? "未安装"}",
        };
        try
        {
            using var db = factory.Create();
            lines.Add($"数据库：{(File.Exists(paths.DatabasePath) ? new FileInfo(paths.DatabasePath).Length / 1024 : 0):N0} KB，"
                + $"已升级到 {db.Database.GetAppliedMigrations().LastOrDefault() ?? "（无）"}，待升级 {db.Database.GetPendingMigrations().Count()} 项");
            lines.Add($"内容：机型 {db.Machines.Count()}，模块 {db.Modules.Count()}，手册 {db.Manuals.Count()}，释义 {db.LabelEntries.Count()}，"
                + $"术语 {db.Terms.Count()}，译文 {db.Translations.Count()}，参考资料 {db.MachineDocuments.Count()}");
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or IOException)
        {
            lines.Add($"数据库无法读取：{ex.Message}");
        }
        return lines;
    }

    /// <summary>Writes the package into the exports folder and returns its path.</summary>
    public string CreatePackage(DateTime now)
    {
        Directory.CreateDirectory(paths.ExportsDir);
        var path = Path.Combine(paths.ExportsDir, $"诊断包-{now:yyyyMMdd-HHmmss}.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        var info = new StringBuilder();
        foreach (var line in Describe())
            info.Append(line).Append('\n');
        info.Append("\n设置（密钥已去除）：\n");
        foreach (var (key, value) in Settings())
            info.Append(key).Append(" = ").Append(Redacted(key, value)).Append('\n');
        Write(zip, "info.txt", info.ToString());

        if (Directory.Exists(paths.LogsDir))
        {
            foreach (var file in Directory.EnumerateFiles(paths.LogsDir, LogSetup.FilePrefix + "*.log")
                         .Where(f => File.GetLastWriteTime(f) >= now.AddDays(-LogDays)))
                Copy(zip, file, "logs/" + Path.GetFileName(file));
        }
        if (Directory.Exists(paths.AiLogsDir))
        {
            foreach (var day in Directory.EnumerateDirectories(paths.AiLogsDir)
                         .Where(d => DateTime.TryParseExact(Path.GetFileName(d), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                              && date >= now.Date.AddDays(-(AiDays - 1))))
                foreach (var file in Directory.EnumerateFiles(day))
                    Copy(zip, file, $"logs/ai/{Path.GetFileName(day)}/{Path.GetFileName(file)}");
        }
        return path;
    }

    private List<(string Key, string Value)> Settings()
    {
        try
        {
            using var db = factory.Create();
            return db.Settings.AsNoTracking().OrderBy(s => s.Key).Select(s => new { s.Key, s.Value }).ToList()
                .Select(s => (s.Key, s.Value)).ToList();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            return [("（无法读取设置）", ex.Message)];
        }
    }

    private static void Write(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    /// <summary>Copies a file that the logger may still have open.</summary>
    private static void Copy(ZipArchive zip, string file, string name)
    {
        using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = zip.CreateEntry(name).Open();
        source.CopyTo(target);
    }
}
