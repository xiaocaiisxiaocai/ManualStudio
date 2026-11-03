using Avalonia;
using System;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Data;
using ManualStudio.Data.Diagnostics;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Desktop;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // Logging starts before anything else, so even a failure while opening the database is recorded.
        using var logging = LogSetup.Start(AppPaths.Default().LogsDir);
        var log = AppLog.For("App");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            log.LogCritical(e.ExceptionObject as Exception, "程序因未处理的错误退出");
            logging.Dispose();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            log.LogError(e.Exception, "后台任务出错，未被处理");
            e.SetObserved();
        };
        log.LogInformation("===== 启动 ManualStudio {Version} =====", AppInfo.Version);
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            log.LogInformation("正常退出");
        }
        catch (Exception ex)
        {
            // Logged once here; rethrowing would make the AppDomain handler log the same failure again.
            log.LogCritical(ex, "程序因未处理的错误退出");
            Environment.ExitCode = 1;
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
