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

public sealed partial class SettingsViewModel(AppServices services) : ViewModelBase, IActivatable, IUnsavedWork
{
    public ObservableCollection<VariableRowViewModel> GlobalVariables { get; } = [];
    public string DataFolder => services.Paths.Root;

    private string _snapshot = "";

    [ObservableProperty] public partial string Author { get; set; } = "";
    [ObservableProperty] public partial string TemplatePath { get; set; } = "";
    [ObservableProperty] public partial string? LogoAsset { get; set; }
    [ObservableProperty] public partial Bitmap? LogoPreview { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";

    public IReadOnlyList<Choice> Engines { get; } =
    [
        new("免费网页通道（无需密钥，填代理即可用）", nameof(TranslationEngine.Web)),
        new("Cloud Translation v3（需要服务账号密钥，可强制术语表）", nameof(TranslationEngine.Cloud)),
    ];

    public IReadOnlyList<Choice> Models { get; } =
    [
        new("标准神经网络翻译（NMT，支持术语表）", "general/nmt"),
        new("Translation LLM（大模型翻译）", "general/translation-llm"),
    ];

    public IReadOnlyList<Choice> Routes { get; } =
    [
        new("中文直接译成各语言", nameof(TranslationRoute.Direct)),
        new("先译英文，再由英文译泰文、越南文", nameof(TranslationRoute.EnglishPivot)),
    ];

    [ObservableProperty] public partial string GoogleProxy { get; set; } = "";
    [ObservableProperty] public partial Choice? Engine { get; set; }
    [ObservableProperty] public partial string GoogleCredentials { get; set; } = "";
    [ObservableProperty] public partial string GoogleProject { get; set; } = "";
    [ObservableProperty] public partial string GoogleLocation { get; set; } = "";
    [ObservableProperty] public partial string GoogleBucket { get; set; } = "";
    [ObservableProperty] public partial string GoogleGlossary { get; set; } = "";
    [ObservableProperty] public partial bool UseGlossary { get; set; }
    [ObservableProperty] public partial Choice? Model { get; set; }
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
        var engine = services.Translation.Engine();
        Engine = Engines.FirstOrDefault(e => (string)e.Value == engine.ToString()) ?? Engines[0];
        GoogleProxy = services.Translation.WebOptions().Proxy;

        var google = services.Translation.GoogleOptions();
        GoogleCredentials = google.CredentialsPath;
        GoogleProject = google.ProjectId;
        GoogleLocation = google.Location;
        GoogleBucket = google.Bucket;
        GoogleGlossary = google.GlossaryId;
        UseGlossary = google.UseGlossary;
        Model = Models.FirstOrDefault(m => (string)m.Value == google.Model) ?? Models[0];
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
        LogoPreview = services.Assets.Exists(LogoAsset) ? new Bitmap(services.Assets.GetPath(LogoAsset!)) : null;

        var values = services.Settings.GlobalVariables();
        GlobalVariables.Clear();
        foreach (var key in VariableCatalog.OfSource(VariableSource.Global).Select(v => v.Key).Concat(values.Keys).Distinct())
        {
            var hint = VariableCatalog.All.FirstOrDefault(v => v.Key == key)?.Description ?? "自定义变量";
            GlobalVariables.Add(new VariableRowViewModel(key, values.GetValueOrDefault(key, ""), hint));
        }
        Status = "";
        _snapshot = Snapshot();
    }

    /// <summary>Every editable setting, so "anything changed?" needs no per-property tracking.</summary>
    private string Snapshot() => string.Join('\u0001',
        Author, TemplatePath, LogoAsset, GoogleProxy, Engine?.Value, GoogleCredentials, GoogleProject, GoogleLocation,
        GoogleBucket, GoogleGlossary, UseGlossary, Model?.Value, Route?.Value,
        AiEndpoint, AiKey, AiModel, AiJsonMode, RecordAiTranscripts,
        string.Join('\u0002', GlobalVariables.Select(v => v.Key + "\u0003" + v.Value)));

    public bool HasUnsavedChanges => Snapshot() != _snapshot;

    public Task<bool> TrySavePendingAsync()
    {
        try
        {
            Save();
            return Task.FromResult(true);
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
        LogoPreview = new Bitmap(services.Assets.GetPath(LogoAsset));
    }

    [RelayCommand]
    private void AddVariable() => GlobalVariables.Add(new VariableRowViewModel("", "", "自定义变量，在内容中以 {名称} 引用"));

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

    [RelayCommand]
    private async Task BrowseCredentials()
    {
        if (await services.Dialogs.PickFileAsync("选择 Google 服务账号密钥", "JSON 密钥", ["*.json"]) is { } path)
            GoogleCredentials = path;
    }

    /// <summary>Saves the Google settings and translates one sentence with the selected engine.</summary>
    [RelayCommand]
    private async Task TestGoogle()
    {
        Save();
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
            var engine = services.Translation.Engine() == TranslationEngine.Web ? "免费网页通道" : "Cloud Translation v3";
            var limitation = services.Translation.Engine() == TranslationEngine.Web
                ? "\n" + GoogleWebTranslationProvider.Limitation
                : "";
            GoogleStatus = $"连接成功（{engine}）：「按此鍵可使輸送馬達反轉。」→「{HtmlProtection.FromHtml(result)}」{limitation}";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or Grpc.Core.RpcException)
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
        Save();
        if (services.Ai.Problem is { } problem)
        {
            AiStatus = problem;
            return;
        }
        IsTesting = true;
        AiStatus = "测试中…";
        try
        {
            var model = await services.Ai.TestAsync(services.Ai.Options());
            AiStatus = $"连接成功，模型回复：{(model.Length == 0 ? "（未报告模型名称）" : model)}";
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
        services.Ai.SaveOptions(new AiOptions { Endpoint = AiEndpoint, ApiKey = AiKey, Model = AiModel, JsonMode = AiJsonMode });
        services.Ai.RecordTranscripts = RecordAiTranscripts;
        services.Settings.Set(TranslationSettingKeys.Engine, Engine?.Value as string);
        services.Settings.Set(TranslationSettingKeys.Proxy, GoogleProxy.Trim());
        services.Settings.Set(TranslationSettingKeys.Credentials, GoogleCredentials.Trim());
        services.Settings.Set(TranslationSettingKeys.Project, GoogleProject.Trim());
        services.Settings.Set(TranslationSettingKeys.Location, GoogleLocation.Trim());
        services.Settings.Set(TranslationSettingKeys.Bucket, GoogleBucket.Trim());
        services.Settings.Set(TranslationSettingKeys.Glossary, GoogleGlossary.Trim());
        services.Settings.Set(TranslationSettingKeys.UseGlossary, UseGlossary ? "true" : "false");
        services.Settings.Set(TranslationSettingKeys.Model, Model?.Value as string);
        services.Settings.Set(TranslationSettingKeys.Route, Route?.Value as string);
        services.Settings.Set(SettingKeys.Author, Author.Trim());
        services.Settings.Set(SettingKeys.WordTemplate, TemplatePath.Trim());
        services.Settings.Set(SettingKeys.CoverLogo, LogoAsset);
        services.Settings.SetGlobalVariables(GlobalVariables
            .Where(v => v.Key.Trim().Length > 0)
            .GroupBy(v => v.Key.Trim())
            .ToDictionary(g => g.Key, g => g.Last().Value));
        Activate();
        Status = "设置已保存。";
    }
}
