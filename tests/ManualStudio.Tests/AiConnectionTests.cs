using Avalonia.Headless;
using Avalonia.Threading;
using ManualStudio.AI;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Desktop.Services;
using ManualStudio.Desktop.ViewModels;
using ManualStudio.Desktop.Views;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace ManualStudio.Tests;

[Collection(nameof(GlobalLogCollection))]
public sealed class AiConnectionUiTests
{
    [Fact]
    public async Task Settings_show_transport_model_and_do_not_test_stale_settings_when_save_is_invalid()
    {
        var data = Directory.CreateTempSubdirectory("ai-connection-ui-").FullName;
        var prior = Environment.GetEnvironmentVariable(AppPaths.RootVariable);
        Environment.SetEnvironmentVariable(AppPaths.RootVariable, data);
        try
        {
            using var session = HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder));
            await session.Dispatch(async () =>
            {
                var client = new FakeChatClient("""{"ok":true,"model":"Claude"}""") { ResponseModelId = "deepseek-server-version" };
                var services = AppServices.Create(_ => client);
                var window = new MainWindow();
                services.Dialogs = new AutoDialogs(new DialogService(window));
                var settings = new SettingsViewModel(services);
                settings.Activate();
                settings.AiEndpoint = "https://example.test/v1";
                settings.AiModel = "deepseek-flash";
                await settings.TestAiCommand.ExecuteAsync(null);
                Assert.Contains("JSON 输出检查通过", settings.AiStatus);
                Assert.Contains("请求模型：deepseek-flash", settings.AiStatus);
                Assert.Contains("接口返回标识：deepseek-server-version", settings.AiStatus);
                Assert.Contains("模型映射", settings.AiStatus);
                Assert.DoesNotContain("Claude", settings.AiStatus);
                Assert.False(settings.HasUnsavedChanges);

                client.ResponseModelId = null;
                await settings.TestAiCommand.ExecuteAsync(null);
                Assert.Contains("接口返回标识：未提供", settings.AiStatus);
                Assert.DoesNotContain("Claude", settings.AiStatus);
                Assert.DoesNotContain("模型映射", settings.AiStatus);

                settings.AiModel = "unsaved-new-model";
                settings.GlobalVariables.Add(new VariableRowViewModel("未填写", "", "test"));
                await settings.TestAiCommand.ExecuteAsync(null);
                Assert.Contains("还没有内容", settings.Status);
                Assert.StartsWith("未执行连接测试", settings.AiStatus);
                Assert.Equal(2, client.Requests.Count);
                Assert.Equal("deepseek-flash", services.Ai.Options().Model);
                Assert.True(settings.HasUnsavedChanges);
                Dispatcher.UIThread.RunJobs();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.RootVariable, prior);
            SqliteConnection.ClearAllPools();
            Directory.Delete(data, true);
        }
    }
}

public sealed class ConfiguredAiConnectionFactAttribute : FactAttribute
{
    public ConfiguredAiConnectionFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MANUALSTUDIO_TEST_CONFIGURED_AI") != "1")
            Skip = "Set MANUALSTUDIO_TEST_CONFIGURED_AI=1 to send one minimal request using locally saved AI settings.";
    }
}

public sealed class ConfiguredAiConnectionTests(ITestOutputHelper output)
{
    [ConfiguredAiConnectionFact]
    [Trait("Category", "External")]
    public async Task Saved_endpoint_returns_valid_json_and_transport_model_metadata()
    {
        var paths = new AppPaths(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ManualStudio"));
        Assert.True(File.Exists(paths.DatabasePath), "Local ManualStudio settings database must exist.");
        var settings = new SettingsService(new DataContextFactory(paths));
        var options = new AiOptions
        {
            Endpoint = settings.Get(AiSettingKeys.Endpoint) ?? "",
            ApiKey = settings.GetSecret(AiSettingKeys.ApiKey) ?? "",
            Model = settings.Get(AiSettingKeys.Model) ?? "",
            JsonMode = settings.Get(AiSettingKeys.JsonMode) != "false",
        };
        Assert.Null(options.Problem);
        using var client = AiClientFactory.Create(options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var result = await new ManualAssistant(client, options).PingAsync(timeout.Token);
        Assert.Equal(options.Model, result.RequestedModel);
        output.WriteLine("JSON check passed. Request model: {0}; response model metadata: {1}", result.RequestedModel, result.ReportedModel ?? "not provided");
    }
}
