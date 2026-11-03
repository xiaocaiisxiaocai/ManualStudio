using System.Text;
using ManualStudio.Core.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using Serilog.Extensions.Logging;

namespace ManualStudio.Data.Diagnostics;

/// <summary>
/// Daily log files in the data folder (<c>logs/manualstudio-yyyyMMdd.log</c>, 30 days). Everything written through
/// <see cref="AppLog"/> ends up there, including full exception stack traces.
/// </summary>
public static class LogSetup
{
    public const int RetainedDays = 30;
    public const string FilePrefix = "manualstudio-";
    private const string Template = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";

    /// <summary>Starts logging; dispose the result to flush and close the file (also safe to call from a crash handler).</summary>
    public static IDisposable Start(string logsFolder)
    {
        Directory.CreateDirectory(logsFolder);
        var logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(logsFolder, FilePrefix + ".log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: null,
                retainedFileTimeLimit: TimeSpan.FromDays(RetainedDays),
                fileSizeLimitBytes: 20 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: true,
                flushToDiskInterval: TimeSpan.FromSeconds(1),
                outputTemplate: Template,
                encoding: new UTF8Encoding(false))
            .CreateLogger();
        var factory = new SerilogLoggerFactory(logger, dispose: true);
        AppLog.Configure(factory);
        return new Session(factory);
    }

    private sealed class Session(SerilogLoggerFactory factory) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            AppLog.Configure(NullLoggerFactory.Instance);
            factory.Dispose();
        }
    }
}
