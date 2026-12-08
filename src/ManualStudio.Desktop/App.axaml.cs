using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Data;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Desktop;

public partial class App : Application
{
    private static readonly ILogger Log = AppLog.For("App");

    /// <summary>More unhandled errors than this per minute means the app is stuck in a failing loop: let it exit.</summary>
    private const int MaxErrorsPerMinute = 20;

    private AppServices? _services;
    private bool _showingError;
    private readonly Queue<DateTime> _recentErrors = new();

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Dispatcher.UIThread.UnhandledException += OnUnhandledException;
            try
            {
                _services = AppServices.Create();
                Converters.Assets = _services.Assets;
                var window = new MainWindow();
                _services.Dialogs = new DialogService(window);
                var mainViewModel = new MainViewModel(_services);
                window.DataContext = mainViewModel;
                desktop.MainWindow = window;
                desktop.Exit += (_, _) =>
                {
                    Converters.ClearBitmapCache();
                    _services?.Dispose();
                };
            }
            catch (Exception ex)
            {
                var id = AppLog.NewErrorId();
                Log.LogCritical(ex, "启动失败（{ErrorId}）", id);
                desktop.MainWindow = StartupErrorWindow(ex, id);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// An error no command expected: logged with an error number the user can quote, and the app keeps running.
    /// </summary>
    private void OnUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var id = AppLog.NewErrorId();
        Log.LogError(e.Exception, "未处理的错误（{ErrorId}）", id);

        var now = DateTime.Now;
        _recentErrors.Enqueue(now);
        while (_recentErrors.Peek() < now.AddMinutes(-1))
            _recentErrors.Dequeue();
        if (_recentErrors.Count > MaxErrorsPerMinute)
        {
            Log.LogCritical("一分钟内出现 {Count} 次未处理的错误，程序退出", _recentErrors.Count);
            return;
        }

        e.Handled = true;
        // Before the main window exists there is no dialog owner; logging with the error id is all that can be done.
        if (_showingError || _services?.Dialogs is null)
            return;
        _showingError = true;
        var message = e.Exception.Message;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await _services.Dialogs.ShowMessageAsync("程序出错",
                    $"刚才的操作没有完成：{message}\n\n错误编号：{id}\n详细情况已记录在日志中。需要协助时，请在「设置 → 日志与诊断」导出诊断包，连同错误编号一起发出。");
            }
            finally
            {
                _showingError = false;
            }
        });
    }

    private static Window StartupErrorWindow(Exception ex, string id)
    {
        var logs = AppPaths.Default().LogsDir;
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "ManualStudio 无法启动", FontSize = 18, FontWeight = Avalonia.Media.FontWeight.SemiBold });
        panel.Children.Add(new SelectableTextBlock { Text = $"{ex.Message}\n\n错误编号：{id}\n日志文件夹：{logs}", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var open = new Button { Content = "打开日志文件夹", HorizontalAlignment = HorizontalAlignment.Left };
        open.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(logs) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Log.LogWarning(ex, "无法打开日志文件夹 {Folder}", logs);
            }
        };
        panel.Children.Add(open);
        return new Window
        {
            Title = "ManualStudio",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = panel,
        };
    }
}
