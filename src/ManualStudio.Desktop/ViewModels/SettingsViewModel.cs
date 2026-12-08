using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.AI;
using ManualStudio.Core.Text;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;

namespace ManualStudio.Desktop.ViewModels;

public sealed partial class SettingsViewModel(AppServices services, LibraryViewModel? contentLibrary = null,
    Action? openOcrTool = null, Func<bool>? hasRunningOperations = null, Action? prepareForRestoredDataExit = null)
    : ViewModelBase, IActivatable, IUnsavedWork
{
    private readonly LibraryViewModel _contentLibrary = contentLibrary ?? new LibraryViewModel(services);
    // Keep the destructive boundary replaceable by an isolated test; production always uses BackupService.Restore.
    internal Action<string> RestoreData { get; set; } = path => services.Backups.Restore(path);
    public ObservableCollection<VariableRowViewModel> GlobalVariables { get; } = [];
    public string DataFolder => services.Paths.Root;

    private string _snapshot = "";

    /// <summary>Built-in variables always exist; only a custom row can be removed from the page.</summary>
    private static readonly HashSet<string> BuiltinVariableKeys =
        VariableCatalog.OfSource(VariableSource.Global).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);

    [ObservableProperty] public partial string Author { get; set; } = "";
    [ObservableProperty] public partial string TemplatePath { get; set; } = "";
    [ObservableProperty] public partial string? LogoAsset { get; set; }
    [ObservableProperty] public partial Bitmap? LogoPreview { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";

    [ObservableProperty] public partial bool IsTesting { get; set; }
    [ObservableProperty] public partial bool IsBackupBusy { get; set; }
    private bool _restoreInProgress;
    private CancellationTokenSource? _testAiCts;

    [ObservableProperty] public partial string AiEndpoint { get; set; } = "";
    [ObservableProperty] public partial string AiKey { get; set; } = "";
    [ObservableProperty] public partial string AiModel { get; set; } = "";
    [ObservableProperty] public partial bool AiJsonMode { get; set; } = true;
    [ObservableProperty] public partial string AiStatus { get; set; } = "";
    [ObservableProperty] public partial bool RecordAiTranscripts { get; set; } = true;
    [ObservableProperty] public partial string DiagnosticsStatus { get; set; } = "";
    [ObservableProperty] public partial string LibraryDataStatus { get; set; } = "";
    public void DiscardPending() => Activate();
    public bool CanOpenOcrTool => openOcrTool is not null;
    [RelayCommand]
    private async Task OpenOcrTool()
    {
        if (await PendingEdits.ResolveAsync(services.Dialogs, this, "打开测试工具前，要保存设置修改吗？")) openOcrTool?.Invoke();
    }

    [RelayCommand]
    private async Task ExportContentLibrary()
    {
        await _contentLibrary.ExportPackCommand.ExecuteAsync(null);
        LibraryDataStatus = _contentLibrary.Status;
    }

    [RelayCommand]
    private async Task ImportContentLibrary()
    {
        try
        {
            await _contentLibrary.ImportPackCommand.ExecuteAsync(null);
            LibraryDataStatus = _contentLibrary.Status;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException)
        {
            UiLog.Failure(ex);
            LibraryDataStatus = "导入未完成：" + ex.Message;
        }
    }

    public string LogsFolder => services.Paths.LogsDir;
    public string Version => $"版本 {AppInfo.Version}";

    public IReadOnlyList<string> AiExamples { get; } =
    [
        "DeepSeek：https://api.deepseek.com/v1，模型 deepseek-chat",
        "通义千问：https://dashscope.aliyuncs.com/compatible-mode/v1，模型 qwen-plus",
        "OpenAI：https://api.openai.com/v1，模型 gpt-4.1",
        "本地 Ollama：http://localhost:11434/v1，模型如 qwen3:14b（无需 Key）",
    ];

    public void Activate()
    {
        var ai = services.Ai.Options();
        AiEndpoint = ai.Endpoint;
        AiKey = ai.ApiKey;
        AiModel = ai.Model;
        AiJsonMode = ai.JsonMode;
        AiStatus = ai.Problem ?? "";
        RecordAiTranscripts = services.Ai.RecordTranscripts;

        Author = services.Settings.Get(SettingKeys.Author) ?? "";
        TemplatePath = services.Settings.Get(SettingKeys.WordTemplate) ?? "";
        LogoAsset = services.Settings.Get(SettingKeys.CoverLogo);
        ReplaceLogoPreview(LoadLogoBitmap(LogoAsset));

        var values = services.Settings.GlobalVariables();
        GlobalVariables.Clear();
        foreach (var key in VariableCatalog.OfSource(VariableSource.Global).Select(v => v.Key).Concat(values.Keys).Distinct())
        {
            var hint = VariableCatalog.All.FirstOrDefault(v => v.Key == key)?.Description ?? "自定义资料";
            var remove = BuiltinVariableKeys.Contains(key)
                ? null
                : new Action<VariableRowViewModel>(row => GlobalVariables.Remove(row));
            GlobalVariables.Add(new VariableRowViewModel(key, values.GetValueOrDefault(key, ""), hint, remove));
        }
        Status = "";
        _snapshot = Snapshot();
    }

    /// <summary>Every editable setting, so "anything changed?" needs no per-property tracking.</summary>
    private string Snapshot() => string.Join('\u0001',
        Author, TemplatePath, LogoAsset,
        AiEndpoint, AiKey, AiModel, AiJsonMode, RecordAiTranscripts,
        string.Join('\u0002', GlobalVariables.Select(v => v.Key + "\u0003" + v.Value)));

    public bool HasUnsavedChanges => Snapshot() != _snapshot;

    public Task<bool> TrySavePendingAsync()
    {
        try
        {
            // Navigation must not continue when a variable row is incomplete; the page keeps the edits and the message.
            return Task.FromResult(SaveCore());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "保存失败：" + ex.Message;
            return Task.FromResult(false);
        }
    }

    [RelayCommand]
    private async Task BrowseTemplate()
    {
        if (await services.Dialogs.PickWordTemplateAsync() is { } path)
            TemplatePath = path;
    }

    [RelayCommand]
    private void ClearTemplate() => TemplatePath = "";

    private Bitmap? LoadLogoBitmap(string? asset)
    {
        if (!services.Assets.Exists(asset))
            return null;
        try
        {
            using var stream = File.OpenRead(services.Assets.GetPath(asset!));
            return new Bitmap(stream);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            return null;
        }
    }

    private void ReplaceLogoPreview(Bitmap? next)
    {
        var previous = LogoPreview;
        LogoPreview = next;
        if (previous is null || ReferenceEquals(previous, next))
            return;
        if (Avalonia.Application.Current is not null && Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            Avalonia.Threading.Dispatcher.UIThread.Post(previous.Dispose, Avalonia.Threading.DispatcherPriority.Background);
        else
            previous.Dispose();
    }

    [RelayCommand]
    private async Task ChangeLogo()
    {
        if (await services.Dialogs.PickImageAsync() is not { } path)
            return;
        try
        {
            LogoAsset = services.Assets.Import(path);
            ReplaceLogoPreview(LoadLogoBitmap(LogoAsset));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            UiLog.Failure(ex);
            Status = "无法加载图片：" + ex.Message;
        }
    }

    [RelayCommand]
    private void AddVariable() =>
        GlobalVariables.Add(new VariableRowViewModel("", "", "填写资料名称和内容",
            row => GlobalVariables.Remove(row)));

    [RelayCommand]
    private void ClearLogo()
    {
        LogoAsset = null;
        ReplaceLogoPreview(null);
    }

    [RelayCommand]
    private void OpenDataFolder() => services.Dialogs.OpenWithShell(services.Paths.Root);

    [ObservableProperty] public partial string BackupStatus { get; set; } = "";

    /// <summary>Database and every picture in one zip, meant to be kept on another disk.</summary>
    [RelayCommand]
    private async Task Backup()
    {
        if (IsBackupBusy)
            return;
        var name = $"ManualStudio备份-{DateTime.Now:yyyyMMdd-HHmm}.zip";
        if (await services.Dialogs.SaveFileAsync("备份全部数据", name, "备份文件", "zip", null) is not { } path)
            return;
        IsBackupBusy = true;
        BackupStatus = "正在创建备份…";
        try
        {
            var info = await Task.Run(() => services.Backups.Create(path));
            BackupStatus = $"已备份：机型 {info.Machines}，手册 {info.Manuals}，模块 {info.Modules}，图片 {info.Pictures} 张。请把备份文件另存到其他磁盘或网盘。";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            UiLog.Failure(ex);
            BackupStatus = "备份失败：" + ex.Message;
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    /// <summary>Replaces all data with a backup, after showing what it contains; the app then restarts.</summary>
    [RelayCommand]
    private async Task Restore()
    {
        if (_restoreInProgress || IsBackupBusy)
            return;
        _restoreInProgress = true;
        try
        {
            if (!await CanRestoreAsync()) return;
            if (await services.Dialogs.PickFileAsync("从备份恢复", "备份文件", ["*.zip"]) is not { } path)
                return;
            BackupInfo info;
            try
            {
                info = await Task.Run(() => services.Backups.Inspect(path));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or System.Text.Json.JsonException)
            {
                UiLog.Failure(ex);
                await services.Dialogs.ShowMessageAsync("无法读取备份", ex.Message);
                return;
            }
            var pictures = info.HasPictures ? $"图片 {info.Pictures} 张" : "不含图片（自动备份，图片仍用数据文件夹中的）";
            if (!await services.Dialogs.ConfirmAsync("从备份恢复",
                    $"备份时间：{info.CreatedAt:yyyy-MM-dd HH:mm}（ManualStudio {info.AppVersion}）\n内容：机型 {info.Machines}，手册 {info.Manuals}，模块 {info.Modules}，{pictures}\n\n"
                    + "恢复会用备份替换当前的全部数据；当前数据库会先另存为 manualstudio.before-restore-日期.db 留底。恢复后软件会自动重新启动。",
                    "恢复"))
                return;
            // File selection and confirmation yield to the dispatcher: a task may have started since the first check.
            if (!await CanRestoreAsync()) return;
            IsBackupBusy = true;
            try
            {
                // Release cached file handles on bitmaps before backup restore replaces assets on disk.
                Converters.ClearBitmapCache();
                ReplaceLogoPreview(null);
                await Task.Run(() => RestoreData(path));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or AggregateException)
            {
                UiLog.Failure(ex);
                ReplaceLogoPreview(LoadLogoBitmap(LogoAsset));
                await services.Dialogs.ShowMessageAsync("恢复失败", ex.Message);
                return;
            }
            finally
            {
                IsBackupBusy = false;
            }
            // Do this before showing any asynchronous dialog: closing now must not save old form values into the new DB.
            prepareForRestoredDataExit?.Invoke();
            try
            {
                await services.Dialogs.ShowMessageAsync("恢复完成", "已从备份恢复。ManualStudio 现在重新启动。");
                System.Diagnostics.Process.Start(Environment.ProcessPath!);
            }
            catch (Exception ex)
            {
                UiLog.Failure(ex);
                try
                {
                    await services.Dialogs.ShowMessageAsync("请重新打开软件",
                        "数据已恢复，但未能自动重新启动。关闭后请重新打开 ManualStudio。\n" + ex.Message);
                }
                catch (Exception dialogError) { UiLog.Failure(dialogError); }
            }
            finally
            {
                // Never return to forms bound to the database which has just been replaced, even if relaunch failed.
                (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
            }
        }
        finally
        {
            _restoreInProgress = false;
        }
    }

    private async Task<bool> CanRestoreAsync()
    {
        if (hasRunningOperations?.Invoke() != true) return true;
        await services.Dialogs.ShowMessageAsync("暂时无法恢复",
            "AI、图片识别或资料导入任务尚未完成，请等待完成后再恢复备份。");
        return false;
    }

    [RelayCommand]
    private void OpenBackups()
    {
        Directory.CreateDirectory(services.Paths.BackupsDir);
        services.Dialogs.OpenWithShell(services.Paths.BackupsDir);
    }

    [RelayCommand]
    private async Task CleanupUnusedAssets()
    {
        if (IsBackupBusy)
            return;
        if (hasRunningOperations?.Invoke() == true)
        {
            BackupStatus = "当前有进行中的任务，请等待完成后再清理未引用图片。";
            return;
        }
        IsBackupBusy = true;
        BackupStatus = "正在扫描未引用图片…";
        try
        {
            var preview = await Task.Run(() => services.AssetGc.Preview());
            if (preview.AbortedOnError)
            {
                BackupStatus = "未执行清理：扫描引用记录时出现异常，已中止以避免误删（" + preview.Error + "）。";
                return;
            }
            if (preview.DeletedFiles == 0 && preview.CleanedTempFiles == 0 && preview.CleanedCalloutFiles == 0)
            {
                BackupStatus = preview.SkippedRecent > 0
                    ? $"暂无可立即清理的旧文件（共扫描 {preview.ScannedFiles} 张，引用中 {preview.ReferencedFiles} 张；另有 {preview.SkippedRecent} 张 24 小时内新建的未引用图片已保留保护）。"
                    : $"无需清理：共扫描 {preview.ScannedFiles} 张图片，全部都在手册、历史版本或自动备份中。";
                return;
            }
            var summary = $"发现可安全清理的旧文件：\n"
                + $"· 未引用图片：{preview.DeletedFiles} 张（约 {FormatBytes(preview.DeletedBytes)}）\n"
                + $"· 临时文件：{preview.CleanedTempFiles} 个\n"
                + $"· 标注缓存：{preview.CleanedCalloutFiles} 个\n\n"
                + "已自动保护：所有手册、历史版本、已发布快照及最近 7 天自动备份引用的图片"
                + (preview.SkippedRecent > 0 ? $"，以及 {preview.SkippedRecent} 张 24 小时内新建的图片" : "")
                + "。\n\n确定永久删除这些无用文件吗？";
            if (!await services.Dialogs.ConfirmAsync("清理无用图片", summary, "清理"))
            {
                BackupStatus = "已取消清理无用图片。";
                return;
            }
            if (hasRunningOperations?.Invoke() == true)
            {
                BackupStatus = "当前有进行中的任务，已取消清理未引用图片。";
                return;
            }
            BackupStatus = "正在清理未引用图片…";
            var report = await Task.Run(() => services.AssetGc.Collect());
            if (report.AbortedOnError)
            {
                BackupStatus = "未执行清理：扫描引用记录时出现异常，已中止以避免误删（" + report.Error + "）。";
            }
            else if (report.DeletedFiles == 0 && report.CleanedTempFiles == 0 && report.CleanedCalloutFiles == 0)
            {
                BackupStatus = report.SkippedRecent > 0
                    ? $"暂无可立即清理的旧文件（共扫描 {report.ScannedFiles} 张，引用中 {report.ReferencedFiles} 张；另有 {report.SkippedRecent} 张 24 小时内新建的未引用图片已保留保护）。"
                    : $"无需清理：共扫描 {report.ScannedFiles} 张图片，全部都在手册、历史版本或自动备份中。";
            }
            else
            {
                BackupStatus = $"清理完成：删除未引用图片 {report.DeletedFiles} 张（释放 {FormatBytes(report.DeletedBytes)}），临时文件 {report.CleanedTempFiles} 个，标注缓存 {report.CleanedCalloutFiles} 个；保留近期图片 {report.SkippedRecent} 张。";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
            or InvalidDataException or System.Text.Json.JsonException or NotSupportedException or FormatException)
        {
            UiLog.Failure(ex);
            BackupStatus = "清理失败：" + ex.Message;
        }
        finally
        {
            IsBackupBusy = false;
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.##} MB",
        >= 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes} B",
    };

    [RelayCommand]
    private void OpenLogs()
    {
        Directory.CreateDirectory(services.Paths.LogsDir);
        services.Dialogs.OpenWithShell(services.Paths.LogsDir);
    }

    /// <summary>Zips recent logs, AI transcripts and settings (without keys) for whoever maintains the software.</summary>
    [RelayCommand]
    private void ExportDiagnostics()
    {
        try
        {
            var path = services.Diagnostics.CreatePackage(DateTime.Now);
            DiagnosticsStatus = $"已生成诊断包：{path}（不含 API Key）。";
            services.Dialogs.OpenWithShell(Path.GetDirectoryName(path)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            UiLog.Failure(ex);
            DiagnosticsStatus = "生成诊断包失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void CancelTestAi() => _testAiCts?.Cancel();

    /// <summary>Saves the AI settings and sends one short request with them.</summary>
    [RelayCommand]
    private async Task TestAi()
    {
        if (IsTesting)
            return;
        try
        {
            if (!SaveCore())
            {
                AiStatus = "未执行连接测试：" + Status;
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "保存失败：" + ex.Message;
            AiStatus = "未执行连接测试：" + Status;
            return;
        }
        _snapshot = Snapshot();
        if (services.Ai.Problem is { } problem)
        {
            AiStatus = problem;
            return;
        }
        using var cts = new CancellationTokenSource();
        _testAiCts = cts;
        IsTesting = true;
        AiStatus = "测试中…";
        try
        {
            var result = await services.Ai.TestAsync(services.Ai.Options(), cts.Token);
            AiStatus = $"连接成功，JSON 输出检查通过。请求模型：{result.RequestedModel}；接口返回标识：{result.ReportedModel ?? "未提供"}。";
            if (result.ReportedModel is not null && !string.Equals(result.RequestedModel, result.ReportedModel, StringComparison.OrdinalIgnoreCase))
                AiStatus += " 返回标识与请求不同，请核对接口的模型映射。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            AiStatus = "已取消连接测试。";
        }
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            AiStatus = "连接失败：" + AiErrors.Describe(ex);
        }
        finally
        {
            if (ReferenceEquals(_testAiCts, cts)) _testAiCts = null;
            IsTesting = false;
        }
    }

    [RelayCommand]
    private void Save()
    {
        try
        {
            if (!SaveCore())
                return;
            Activate();
            Status = "设置已保存。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            UiLog.Failure(ex);
            Status = "保存失败：" + ex.Message;
        }
    }

    /// <summary>
    /// Validates and writes the page. Returns false when a company variable is incomplete or duplicated: the message is
    /// already in <see cref="Status"/> and nothing was written, so the user can fix the row instead of losing it silently.
    /// </summary>
    private bool SaveCore()
    {
        var rows = GlobalVariables.Select(v => (Key: v.Key.Trim(), Value: v.Value.Trim())).ToList();
        // An empty built-in row is a placeholder, not an incomplete edit; an empty custom row would silently disappear.
        var missingValue = rows
            .Where(r => r.Key.Length > 0 && r.Value.Length == 0 && !BuiltinVariableKeys.Contains(r.Key))
            .Select(r => r.Key)
            .FirstOrDefault();
        if (missingValue is not null)
        {
            Status = $"公司资料「{missingValue}」还没有内容；请填写，或删除这一行。";
            return false;
        }
        var missingKey = rows.Where(r => r.Key.Length == 0 && r.Value.Length > 0).Select(r => r.Value).FirstOrDefault();
        if (missingKey is not null)
        {
            Status = $"有一行公司资料只填了内容「{missingKey}」，但没有名称；请补上名称或删除这一行。";
            return false;
        }
        var duplicate = rows.Where(r => r.Key.Length > 0).GroupBy(r => r.Key).FirstOrDefault(g => g.Count() > 1)?.Key;
        if (duplicate is not null)
        {
            Status = $"公司资料「{duplicate}」重复了；请合并成一行后再保存。";
            return false;
        }
        var variables = rows.Where(r => r.Key.Length > 0).ToDictionary(r => r.Key, r => r.Value);

        services.Ai.SaveOptions(new AiOptions { Endpoint = AiEndpoint, ApiKey = AiKey, Model = AiModel, JsonMode = AiJsonMode });
        services.Ai.RecordTranscripts = RecordAiTranscripts;
        services.Settings.SetMany(new Dictionary<string, string?>
        {
            [SettingKeys.Author] = Author.Trim(),
            [SettingKeys.WordTemplate] = TemplatePath.Trim(),
            [SettingKeys.CoverLogo] = LogoAsset,
        }, variables);
        return true;
    }

}
