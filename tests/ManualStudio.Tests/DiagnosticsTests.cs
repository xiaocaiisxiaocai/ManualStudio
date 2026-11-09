using Microsoft.EntityFrameworkCore;
using System.IO.Compression;
using ManualStudio.AI;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Diagnostics;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Tests;

/// <summary>Log files, AI transcripts and the diagnostics package. Not run in parallel: <see cref="AppLog"/> is global.</summary>
[Collection(nameof(GlobalLogCollection))]
public sealed class DiagnosticsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-diag-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly SettingsService _settings;
    private readonly ManualService _manuals;

    public DiagnosticsTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        var assets = new AssetStore(_paths);
        _settings = new SettingsService(_factory);
        _manuals = new ManualService(_factory, _settings, assets);
        DataBootstrap.Initialize(_paths, _factory, assets, SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void Log_files_get_messages_and_full_stack_traces()
    {
        using (LogSetup.Start(_paths.LogsDir))
        {
            AppLog.For("OCR").LogInformation("OCR {File}：{Count} 处文字", "auto.png", 21);
            try
            {
                throw new InvalidDataException("测试错误");
            }
            catch (InvalidDataException ex)
            {
                AppLog.For("UI").LogWarning(ex, "导入失败（{ErrorId}）", "E0001");
            }
        }

        var file = Assert.Single(Directory.GetFiles(_paths.LogsDir, LogSetup.FilePrefix + "*.log"));
        var text = ReadShared(file);
        Assert.Contains("[INF] OCR: OCR auto.png：21 处文字", text);
        Assert.Contains("[WRN] UI: 导入失败（E0001）", text);
        Assert.Contains("System.IO.InvalidDataException: 测试错误", text);
        Assert.Contains(nameof(Log_files_get_messages_and_full_stack_traces), text);

        // After the session ends, logging goes nowhere instead of failing.
        AppLog.For("OCR").LogInformation("不会写入");
        Assert.DoesNotContain("不会写入", ReadShared(file));
        Assert.Matches(@"^E\d{12}$", AppLog.NewErrorId());
    }

    [Fact]
    public async Task Ai_requests_and_replies_are_recorded_without_the_key()
    {
        var client = new FakeChatClient("""{"rows":[{"message":"升降伺服異常","actions":["檢查伺服"]}]}""") { ResponseModelId = "server-model-version" };
        var service = new AiService(_factory, _settings, _manuals, _ => client, _paths.AiLogsDir);
        service.SaveOptions(new AiOptions { Endpoint = "https://api.example.com/v1", ApiKey = "sk-very-secret", Model = "test-model" });
        var machineId = new MachineService(_factory).List().Single().Id;
        service.AddDocument(machineId, "報警列表.csv", "M100 | 升降伺服異常");
        Assert.True(service.RecordTranscripts);

        await service.DraftSectionAsync(machineId, ModuleType.FaultTable, []);

        var file = Assert.Single(Directory.GetFiles(_paths.AiLogsDir, "*.txt", SearchOption.AllDirectories));
        Assert.Contains("故障表起草", Path.GetFileName(file));
        var text = File.ReadAllText(file);
        Assert.Contains("模型：test-model", text);
        Assert.Contains("接口返回模型标识：server-model-version", text);
        Assert.Contains("接口：https://api.example.com", text);
        Assert.Contains("===== system =====", text);
        Assert.Contains("不得編造", text);
        Assert.Contains("M100 | 升降伺服異常", text);
        Assert.Contains("===== 回复 =====\n{\"rows\"", text);
        Assert.DoesNotContain("sk-very-secret", text);

        service.RecordTranscripts = false;
        await service.DraftSectionAsync(machineId, ModuleType.FaultTable, []);
        Assert.Single(Directory.GetFiles(_paths.AiLogsDir, "*.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Failed_ai_requests_are_recorded_with_the_error()
    {
        var recorded = new List<AiExchange>();
        var recorder = new ListRecorder(recorded);
        var failing = new FakeChatClient((_, _) => throw new HttpRequestException("連線逾時"));
        var assistant = new ManualAssistant(failing, new AiOptions { Endpoint = "http://x/v1", Model = "m" }, recorder);

        await Assert.ThrowsAsync<HttpRequestException>(() => assistant.PingAsync());

        var exchange = Assert.Single(recorded);
        Assert.Equal("连接测试", exchange.Feature);
        Assert.Equal("HttpRequestException: 連線逾時", exchange.Error);

        // A reply that is not JSON is retried, and both attempts are kept.
        recorded.Clear();
        var chatty = new FakeChatClient((_, call) => call == 1 ? "好的！" : """{"ok":true}""");
        await new ManualAssistant(chatty, new AiOptions { Endpoint = "http://x/v1", Model = "m" }, recorder).PingAsync();
        Assert.Equal([1, 2], recorded.Select(r => r.Attempt));
        Assert.Equal("好的！", recorded[0].Response);
    }

    private sealed class ListRecorder(List<AiExchange> list) : IAiRecorder
    {
        public void Record(AiExchange exchange) => list.Add(exchange);
    }

    [Fact]
    public void Old_ai_transcripts_are_removed()
    {
        var today = new DateTime(2026, 11, 20);
        foreach (var day in new[] { "2026-11-01", "2026-11-06", "2026-11-07", "2026-11-19", "notes" })
            Directory.CreateDirectory(Path.Combine(_paths.AiLogsDir, day));

        AiTranscriptRecorder.Cleanup(_paths.AiLogsDir, today);

        Assert.Equal(["2026-11-07", "2026-11-19", "notes"], Directory.GetDirectories(_paths.AiLogsDir).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void Diagnostics_package_has_logs_and_settings_but_no_secrets()
    {
        _settings.SetSecret(AiSettingKeys.ApiKey, "sk-very-secret");
        _settings.Set(AiSettingKeys.Model, "deepseek-chat");
        _settings.Set(AiSettingKeys.Endpoint, "https://user:password@api.example.com/tenant/private?token=secret");
        _settings.Set(TranslationSettingKeys.Proxy, "http://user:password@proxy.example.com:8080/private?token=secret");
        _settings.Set(TranslationSettingKeys.Endpoint, "https://user:password@mirror.example.com/translate?key=secret");
        _settings.Set("google.credentials", @"C:\Users\someone\keys\service-account.json");
        _settings.Set("google.project", "private-project");
        using (LogSetup.Start(_paths.LogsDir))
            AppLog.For("App").LogInformation("启动测试");
        new AiTranscriptRecorder(_paths.AiLogsDir).Record(new AiExchange("语义校对", "m", "http://x/v1", [], "{}", TimeSpan.FromSeconds(1), 1, null, null, null));
        var diagnostics = new DiagnosticsService(_paths, _factory, "1.0.0+abc1234");

        var lines = diagnostics.Describe();
        Assert.Equal("ManualStudio 1.0.0+abc1234", lines[0]);
        string latestMigration;
        using (var db = _factory.Create()) latestMigration = db.Database.GetMigrations().Last();
        Assert.Contains(lines, l => l.StartsWith("数据库：", StringComparison.Ordinal) && l.Contains(latestMigration) && l.Contains("待升级 0 项"));

        var path = diagnostics.CreatePackage(DateTime.Now);

        Assert.StartsWith(_paths.ExportsDir, path);
        using var zip = ZipFile.OpenRead(path);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("info.txt", names);
        Assert.Contains(names, n => n.StartsWith("logs/manualstudio-", StringComparison.Ordinal));
        Assert.Contains(names, n => n.StartsWith("logs/ai/", StringComparison.Ordinal) && n.EndsWith("语义校对-1.txt", StringComparison.Ordinal));
        using var reader = new StreamReader(zip.GetEntry("info.txt")!.Open());
        var info = reader.ReadToEnd();
        Assert.Contains("ai.model = deepseek-chat", info);
        Assert.Contains("ai.endpoint = https://api.example.com", info);
        Assert.Contains("google.proxy = http://proxy.example.com:8080", info);
        Assert.Contains("translation.endpoint = https://mirror.example.com", info);
        Assert.Contains("google.credentials = （已废弃，不导出）", info);
        Assert.Contains("google.project = （已废弃，不导出）", info);
        Assert.Contains("ai.key = （已设置，不导出）", info);
        Assert.DoesNotContain("service-account.json", info);
        Assert.DoesNotContain("someone", info);
        Assert.DoesNotContain("private-project", info);
        Assert.DoesNotContain("sk-very-secret", info);
        Assert.DoesNotContain("dpapi:", info);
        Assert.DoesNotContain("password", info);
        Assert.DoesNotContain("tenant", info);
        Assert.DoesNotContain("token", info);
    }
}

[CollectionDefinition(nameof(GlobalLogCollection), DisableParallelization = true)]
public sealed class GlobalLogCollection;
