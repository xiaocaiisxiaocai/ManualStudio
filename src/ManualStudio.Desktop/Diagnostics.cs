using System.Reflection;
using System.Runtime.CompilerServices;
using ManualStudio.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Desktop;

public static class AppInfo
{
    /// <summary>Version with the short git commit, e.g. "1.0.0+3090204".</summary>
    public static string Version { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var version = typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
        var plus = version.IndexOf('+');
        return plus >= 0 && version.Length > plus + 8 ? version[..(plus + 8)] : version;
    }
}

internal static class UiLog
{
    private static readonly ILogger Log = AppLog.For("UI");

    /// <summary>Records an error the user was shown, with its stack trace and the page and command it came from.</summary>
    public static void Failure(Exception ex, [CallerMemberName] string action = "", [CallerFilePath] string file = "") =>
        Log.LogWarning(ex, "{Page}.{Action} 失败：{Message}", PageName(file), action, ex.Message);

    /// <summary>
    /// "WorkbenchViewModel.cs" and "WorkbenchView.axaml.cs" both become "Workbench", so the log reads the same from a
    /// view model and from code-behind.
    /// </summary>
    private static string PageName(string file) =>
        Path.GetFileNameWithoutExtension(file)
            .Replace(".axaml", "", StringComparison.Ordinal)
            .Replace("ViewModel", "", StringComparison.Ordinal)
            .Replace("View", "", StringComparison.Ordinal);
}
