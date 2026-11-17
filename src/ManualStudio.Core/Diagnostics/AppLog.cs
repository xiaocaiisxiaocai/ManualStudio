using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ManualStudio.Core.Diagnostics;

/// <summary>
/// Application log. Libraries write through <see cref="For"/>; the desktop app points it at rolling log files at startup, so
/// a problem on a user's machine can be traced from the log folder. Until then (and in most tests) messages go nowhere.
/// </summary>
public static class AppLog
{
    private static ILoggerFactory _factory = NullLoggerFactory.Instance;

    public static void Configure(ILoggerFactory factory) => _factory = factory;

    /// <summary>Associates sensitive request values with a thrown exception without changing its public type.</summary>
    public static void ProtectException(Exception exception, params string?[] secrets) => LogRedaction.Protect(exception, secrets);

    /// <summary>Safe for log messages and user-visible failures, including secrets attached to inner exceptions.</summary>
    public static string SafeText(string text, Exception? exception = null) => LogRedaction.Text(text, exception);

    /// <summary>A logger for one area (OCR, AI, Capture…). Safe to keep in a static field: it follows <see cref="Configure"/>.</summary>
    public static ILogger For(string area) => new AreaLogger(area);

    /// <summary>Short id shown to the user next to an error message and written into the log with the error.</summary>
    public static string NewErrorId() => $"E{DateTime.Now:MMddHHmmss}{Random.Shared.Next(100):D2}";

    /// <summary>Milliseconds since <paramref name="started"/>, for "took N ms" entries.</summary>
    public static long Since(long started) => (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private sealed class AreaLogger(string area) : ILogger
    {
        private ILoggerFactory? _source;
        private ILogger _inner = NullLogger.Instance;

        private ILogger Inner
        {
            get
            {
                var factory = _factory;
                if (!ReferenceEquals(factory, _source))
                {
                    _inner = factory.CreateLogger(area);
                    _source = factory;
                }
                return _inner;
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => Inner.BeginScope(SafeText(state.ToString() ?? ""));
        public bool IsEnabled(LogLevel logLevel) => Inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!Inner.IsEnabled(logLevel)) return;
            var rendered = SafeText(formatter(state, exception), exception);
            if (exception is not null)
                rendered += Environment.NewLine + SafeText(exception.ToString(), exception);
            // Never pass raw state or the original exception to a sink: a structured provider could otherwise
            // serialize their unredacted properties even when its displayed message has already been cleaned.
            Inner.Log(logLevel, eventId, rendered, null, static (message, _) => message);
        }
    }
}
