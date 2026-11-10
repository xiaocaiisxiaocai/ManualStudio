using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ManualStudio.AI;
using ManualStudio.Core.Text;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;
using ManualStudio.Translation;

namespace ManualStudio.Desktop.ViewModels;

public sealed partial class SettingsViewModel(AppServices services, LibraryViewModel? contentLibrary = null, Action? openOcrTool = null) : ViewModelBase, IActivatable, IUnsavedWork
{
    private readonly LibraryViewModel _contentLibrary = contentLibrary ?? new LibraryViewModel(services);
    public ObservableCollection<VariableRowViewModel> GlobalVariables { get; } = [];
    public string DataFolder => services.Paths.Root;

    private string _snapshot = "";
    private string _translationSnapshot = "";

    /// <summary>Built-in variables always exist; only a custom row can be removed from the page.</summary>
    private static readonly HashSet<string> BuiltinVariableKeys =
        VariableCatalog.OfSource(VariableSource.Global).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);

    [ObservableProperty] public partial string Author { get; set; } = "";
    [ObservableProperty] public partial string TemplatePath { get; set; } = "";
    [ObservableProperty] public partial string? LogoAsset { get; set; }
    [ObservableProperty] public partial Bitmap? LogoPreview { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";

    public IReadOnlyList<Choice> Routes { get; } =
    [
        new("中文直接译成各语言", nameof(TranslationRoute.Direct)),
        new("先译英文，再由英文译泰文、越南文", nameof(TranslationRoute.EnglishPivot)),
    ];

    [ObservableProperty] public partial string GoogleProxy { get; set; } = "";
    [ObservableProperty] public partial string TranslationEndpoint { get; set; } = "";
    [ObservableProperty] public partial Choice? Route { get; set; }
    [ObservableProperty] public partial string GoogleStatus { get; set; } = "";
    [ObservableProperty] public partial bool IsTesting { get; set; }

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
        GoogleProxy = services.Translation.WebOptions().Proxy;
        TranslationEndpoint = services.Settings.Get(TranslationSettingKeys.Endpoint) ?? "";
        Route = Routes.First(r => (string)r.Value == services.Translation.Route().ToString());
        GoogleStatus = services.Translation.ProviderProblem() ?? "";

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
        LogoPreview?.Dispose();
        LogoPreview = services.Assets.Exists(LogoAsset) ? new Bitmap(services.Assets.GetPath(LogoAsset!)) : null;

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
        _translationSnapshot = TranslationSnapshot();
    }

    /// <summary>Every non-translation editable setting, so "anything changed?" needs no per-property tracking.</summary>
    private string Snapshot() => string.Join('\u0001',
        Author, TemplatePath, LogoAsset,
        AiEndpoint, AiKey, AiModel, AiJsonMode, RecordAiTranscripts,
        string.Join('\u0002', GlobalVariables.Select(v => v.Key + "\u0003" + v.Value)));

    /// <summary>The translation settings have their own snapshot, because "保存并测试连接" saves them alone.</summary>
    private string TranslationSnapshot() => string.Join('\u0001', GoogleProxy, TranslationEndpoint, Route?.Value);

    public bool HasUnsavedChanges => Snapshot() != _snapshot || TranslationSnapshot() != _translationSnapshot;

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

    [RelayCommand]
    private async Task ChangeLogo()
    {
        if (await services.Dialogs.PickImageAsync() is not { } path)
            return;
        LogoAsset = services.Assets.Import(path);
        LogoPreview?.Dispose();
        LogoPreview = new Bitmap(services.Assets.GetPath(LogoAsset));
    }

    [RelayCommand]
    private void AddVariable() =>
        GlobalVariables.Add(new VariableRowViewModel("", "", "填写资料名称和内容",
            row => GlobalVariables.Remove(row)));

    [RelayCommand]
    private void ClearLogo()
    {
        LogoAsset = null;
        LogoPreview?.Dispose();
        LogoPreview = null;
    }

    [RelayCommand]
    private void OpenDataFolder() => services.Dialogs.OpenWithShell(services.Paths.Root);

    [ObservableProperty] public partial string BackupStatus { get; set; } = "";

    /// <summary>Database and every picture in one zip, meant to be kept on another disk.</summary>
    [RelayCommand]
    private async Task Backup()
    {
        var name = $"ManualStudio备份-{DateTime.Now:yyyyMMdd-HHmm}.zip";
        if (await services.Dialogs.SaveFileAsync("备份全部数据", name, "备份文件", "zip", null) is not { } path)
            return;
        try
        {
            var info = services.Backups.Create(path);
            BackupStatus = $"已备份：机型 {info.Machines}，手册 {info.Manuals}，模块 {info.Modules}，图片 {info.Pictures} 张。请把备份文件另存到其他磁盘或网盘。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            UiLog.Failure(ex);
            BackupStatus = "备份失败：" + ex.Message;
        }
    }

    /// <summary>Replaces all data with a backup, after showing what it contains; the app then restarts.</summary>
    [RelayCommand]
    private async Task Restore()
    {
        if (await services.Dialogs.PickFileAsync("从备份恢复", "备份文件", ["*.zip"]) is not { } path)
            return;
        BackupInfo info;
        try
        {
            info = services.Backups.Inspect(path);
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
        try
        {
            services.Backups.Restore(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            UiLog.Failure(ex);
            await services.Dialogs.ShowMessageAsync("恢复失败", ex.Message + "\n当前数据没有改动。");
            return;
        }
        await services.Dialogs.ShowMessageAsync("恢复完成", "已从备份恢复。ManualStudio 现在重新启动。");
        System.Diagnostics.Process.Start(Environment.ProcessPath!);
        (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    [RelayCommand]
    private void OpenBackups()
    {
        Directory.CreateDirectory(services.Paths.BackupsDir);
        services.Dialogs.OpenWithShell(services.Paths.BackupsDir);
    }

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

    /// <summary>Saves the translation settings and translates one sentence.</summary>
    [RelayCommand]
    private async Task TestGoogle()
    {
        SaveTranslationSettings();
        if (services.Translation.ProviderProblem() is { } problem)
        {
            GoogleStatus = problem;
            return;
        }
        IsTesting = true;
        GoogleStatus = "测试中…";
        try
        {
            var result = await services.Translation.TestProviderAsync();
            GoogleStatus = "连接成功：「按此鍵可使輸送馬達反轉。」→「" + HtmlProtection.FromHtml(result) + "」\n" + GoogleWebTranslationProvider.Limitation;
        }
        catch (OperationCanceledException ex)
        {
            UiLog.Failure(ex);
            GoogleStatus = "连接失败：请求超时或已取消。请检查代理是否可用。";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
        {
            UiLog.Failure(ex);
            GoogleStatus = "连接失败：" + ex.Message;
        }
        finally
        {
            IsTesting = false;
        }
    }

    /// <summary>Saves the AI settings and sends one short request with them.</summary>
    [RelayCommand]
    private async Task TestAi()
    {
        if (!SaveCore())
        {
            AiStatus = "未执行连接测试：" + Status;
            return;
        }
        _snapshot = Snapshot();
        _translationSnapshot = TranslationSnapshot();
        if (services.Ai.Problem is { } problem)
        {
            AiStatus = problem;
            return;
        }
        IsTesting = true;
        AiStatus = "测试中…";
        try
        {
            var result = await services.Ai.TestAsync(services.Ai.Options());
            AiStatus = $"连接成功，JSON 输出检查通过。请求模型：{result.RequestedModel}；接口返回标识：{result.ReportedModel ?? "未提供"}。";
            if (result.ReportedModel is not null && !string.Equals(result.RequestedModel, result.ReportedModel, StringComparison.OrdinalIgnoreCase))
                AiStatus += " 返回标识与请求不同，请核对接口的模型映射。";
        }
        catch (Exception ex) when (AiErrors.IsExpected(ex))
        {
            UiLog.Failure(ex);
            AiStatus = "连接失败：" + AiErrors.Describe(ex);
        }
        finally
        {
            IsTesting = false;
        }
    }

    [RelayCommand]
    private void Save()
    {
        if (!SaveCore())
            return;
        // A connection test result is still valid after saving; Activate would otherwise clear it.
        var tested = GoogleStatus.StartsWith("连接成功", StringComparison.Ordinal) ? GoogleStatus : null;
        Activate();
        if (tested is not null)
            GoogleStatus = tested;
        Status = "设置已保存。";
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
            [TranslationSettingKeys.Proxy] = GoogleProxy.Trim(),
            [TranslationSettingKeys.Endpoint] = TranslationEndpoint.Trim(),
            [TranslationSettingKeys.Route] = Route?.Value as string,
            [SettingKeys.Author] = Author.Trim(),
            [SettingKeys.WordTemplate] = TemplatePath.Trim(),
            [SettingKeys.CoverLogo] = LogoAsset,
        }, variables);
        return true;
    }

    /// <summary>Persists only the translation settings, so testing the connection does not save unrelated edits.</summary>
    private void SaveTranslationSettings()
    {
        services.Settings.SetMany(new Dictionary<string, string?>
        {
            [TranslationSettingKeys.Proxy] = GoogleProxy.Trim(),
            [TranslationSettingKeys.Endpoint] = TranslationEndpoint.Trim(),
            [TranslationSettingKeys.Route] = Route?.Value as string,
        });
        // What "保存并测试连接" wrote is saved; the rest of the page keeps its own dirty state.
        _translationSnapshot = TranslationSnapshot();
    }
}
