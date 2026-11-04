using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Translation;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

/// <summary>
/// Translation settings after the Cloud engine was removed: one web channel, an optional endpoint override, and the
/// route fallback. Also covers the atomic save used by the settings page.
/// </summary>
public sealed class TranslationSettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-settings-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly AssetStore _assets;
    private readonly SettingsService _settings;
    private readonly TranslationService _translation;

    public TranslationSettingsTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        _assets = new AssetStore(_paths);
        _settings = new SettingsService(_factory);
        _translation = new TranslationService(_factory, _settings);
        DataBootstrap.Initialize(_paths, _factory, _assets, null);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void An_empty_proxy_is_valid_and_the_endpoint_defaults_to_the_official_one()
    {
        Assert.Null(_translation.ProviderProblem());
        Assert.Equal(GoogleWebOptions.DefaultEndpoint, _translation.WebOptions().Endpoint);
    }

    [Fact]
    public void A_bad_proxy_and_a_bad_endpoint_are_reported_separately()
    {
        _settings.Set(TranslationSettingKeys.Proxy, "socks5://127.0.0.1:1080");
        Assert.Contains("HTTP 代理", _translation.ProviderProblem());

        _settings.Set(TranslationSettingKeys.Proxy, "http://127.0.0.1:7890");
        Assert.Null(_translation.ProviderProblem());

        _settings.Set(TranslationSettingKeys.Endpoint, "translate.googleapis.com/translate_a/single");
        Assert.Contains("接口地址", _translation.ProviderProblem());
    }

    [Fact]
    public void An_endpoint_override_reaches_the_provider_options()
    {
        _settings.Set(TranslationSettingKeys.Endpoint, " https://mirror.example.com/translate_a/single ");

        Assert.Equal("https://mirror.example.com/translate_a/single", _translation.WebOptions().Endpoint);
        Assert.Null(_translation.ProviderProblem());
    }

    [Fact]
    public void The_route_falls_back_to_direct_and_round_trips()
    {
        Assert.Equal(TranslationRoute.Direct, _translation.Route());

        _settings.Set(TranslationSettingKeys.Route, nameof(TranslationRoute.EnglishPivot));
        Assert.Equal(TranslationRoute.EnglishPivot, _translation.Route());
    }

    [Fact]
    public void Saving_many_settings_writes_the_variables_and_removes_cleared_keys()
    {
        _settings.Set(SettingKeys.Author, "旧作者");
        _settings.Set(SettingKeys.WordTemplate, @"C:\templates\old.docx");

        _settings.SetMany(new Dictionary<string, string?>
        {
            [SettingKeys.Author] = "新作者",
            [SettingKeys.WordTemplate] = null,
        }, new Dictionary<string, string> { ["公司電話"] = "03-1234-5678" });

        Assert.Equal("新作者", _settings.Get(SettingKeys.Author));
        Assert.Null(_settings.Get(SettingKeys.WordTemplate));
        Assert.Equal("03-1234-5678", _settings.GlobalVariables()["公司電話"]);
    }

    [Fact]
    public void Obsolete_google_rows_are_removed_on_startup_while_the_proxy_stays()
    {
        _settings.Set("google.credentials", @"C:\Users\someone\service-account.json");
        _settings.Set("google.engine", "Cloud");
        _settings.Set("google.project", "manualstudio-terms");
        _settings.Set(TranslationSettingKeys.Proxy, "http://127.0.0.1:7890");

        DataBootstrap.Initialize(_paths, _factory, _assets, null);

        Assert.Null(_settings.Get("google.credentials"));
        Assert.Null(_settings.Get("google.engine"));
        Assert.Null(_settings.Get("google.project"));
        Assert.Equal("http://127.0.0.1:7890", _settings.Get(TranslationSettingKeys.Proxy));
    }
}
