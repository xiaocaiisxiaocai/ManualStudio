using ManualStudio.AI;
using ManualStudio.Automation.Contracts.Common;
using ManualStudio.Core.Model;
using ManualStudio.Data;
using ManualStudio.Data.Services;
using ManualStudio.Data.Translation;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Xunit;

namespace ManualStudio.Tests;

/// <summary>
/// The AI safety checker only reports: blocking stops delivery, warnings need a person, and a missing model must come
/// back as Unavailable instead of quietly counting as "checked and fine".
/// </summary>
public sealed class AiTranslationSafetyCheckerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ms-safety-").FullName;
    private readonly AppPaths _paths;
    private readonly DataContextFactory _factory;
    private readonly SettingsService _settings;
    private readonly ManualService _manuals;

    public AiTranslationSafetyCheckerTests()
    {
        _paths = new AppPaths(_root);
        _factory = new DataContextFactory(_paths);
        using (var db = _factory.Create()) db.Database.Migrate();
        _settings = new SettingsService(_factory);
        _manuals = new ManualService(_factory, _settings, new AssetStore(_paths));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private AiService NewAi(FakeChatClient chat)
    {
        var ai = new AiService(_factory, _settings, _manuals, _ => chat);
        ai.SaveOptions(new AiOptions { Endpoint = "http://localhost:11434/v1", Model = "test" });
        return ai;
    }

    private static IReadOnlyList<TranslationSample> Samples() =>
        [new TranslationSample("en", "按此鍵前進。", "Press forward.")];

    [Fact]
    public async Task Blocking_finding_stops_delivery()
    {
        var chat = new FakeChatClient("""{"findings":[{"index":1,"problem":"粗俗用語","severity":"blocking"}]}""");
        var report = await new AiTranslationSafetyChecker(NewAi(chat)).CheckAsync(Samples());

        Assert.True(report.IsSuccess);
        Assert.Equal(SafetyStatus.Blocked, report.Value!.Status);
        var finding = Assert.Single(report.Value.Findings);
        Assert.Equal(SafetySeverity.Blocking, finding.Severity);
        Assert.Equal("Press forward.", finding.Target);
    }

    [Fact]
    public async Task Warnings_need_a_person_but_do_not_block()
    {
        var chat = new FakeChatClient("""{"findings":[{"index":1,"problem":"語氣不當","severity":"warning"}]}""");
        var report = await new AiTranslationSafetyChecker(NewAi(chat)).CheckAsync(Samples());

        Assert.Equal(SafetyStatus.Warnings, report.Value!.Status);
        Assert.Equal(SafetySeverity.Warning, Assert.Single(report.Value.Findings).Severity);
    }

    [Fact]
    public async Task Clean_translations_pass()
    {
        var chat = new FakeChatClient("""{"findings":[]}""");
        var report = await new AiTranslationSafetyChecker(NewAi(chat)).CheckAsync(Samples());

        Assert.Equal(SafetyStatus.Passed, report.Value!.Status);
        Assert.Empty(report.Value.Findings);
    }

    [Fact]
    public async Task Out_of_range_indices_are_dropped_not_trusted()
    {
        var chat = new FakeChatClient("""{"findings":[{"index":99,"problem":"幻覺","severity":"blocking"}]}""");
        var report = await new AiTranslationSafetyChecker(NewAi(chat)).CheckAsync(Samples());

        Assert.Equal(SafetyStatus.Passed, report.Value!.Status);
    }

    [Fact]
    public async Task Missing_model_is_reported_as_unavailable_not_passed()
    {
        var ai = new AiService(_factory, _settings, _manuals, _ => new FakeChatClient("{}"));
        var report = await new AiTranslationSafetyChecker(ai).CheckAsync(Samples());

        Assert.False(report.IsSuccess);
        Assert.Equal(AutomationErrorCodes.ProviderUnavailable, report.ErrorCode);
    }
}
