using ManualStudio.Data;
using ManualStudio.Data.Services;
using Microsoft.Data.Sqlite;

namespace ManualStudio.Tests;

/// <summary>The atomic save used by the settings page, and the startup cleanup of settings of removed features.</summary>
public sealed class SettingsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-settings-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly AssetStore _assets;
    private readonly SettingsService _settings;

    public SettingsTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        _assets = new AssetStore(_paths);
        _settings = new SettingsService(_factory);
        DataBootstrap.Initialize(_paths, _factory, _assets, null);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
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
    public void Settings_of_the_removed_translation_feature_are_deleted_on_startup()
    {
        _settings.Set("google.credentials", @"C:\Users\someone\service-account.json");
        _settings.Set("google.proxy", "http://127.0.0.1:7890");
        _settings.Set("translation.endpoint", "https://mirror.example.com/translate_a/single");
        _settings.Set("translation.route", "EnglishPivot");
        _settings.Set(SettingKeys.Author, "作者");

        DataBootstrap.Initialize(_paths, _factory, _assets, null);

        Assert.Null(_settings.Get("google.credentials"));
        Assert.Null(_settings.Get("google.proxy"));
        Assert.Null(_settings.Get("translation.endpoint"));
        Assert.Null(_settings.Get("translation.route"));
        Assert.Equal("作者", _settings.Get(SettingKeys.Author));
    }
}
