using ManualStudio.AI;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Data;
using ManualStudio.Data.Diagnostics;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using ManualStudio.Ocr;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Desktop.Services;

/// <summary>Application-wide services, created once at startup.</summary>
public sealed class AppServices : IDisposable
{
    private readonly Lazy<PaddleOcrEngine> _ocr = new(() => new PaddleOcrEngine());

    private AppServices(AppPaths paths, Func<AiOptions, IChatClient>? chatClients)
    {
        Paths = paths;
        var factory = new DataContextFactory(paths);
        Assets = new AssetStore(paths);
        AssetGc = new AssetGarbageCollector(paths, factory);
        Settings = new SettingsService(factory);
        Library = new LibraryService(factory);
        Machines = new MachineService(factory);
        Manuals = new ManualService(factory, Settings, Assets);
        SixChapterManuals = new SixChapterManualService(factory);
        ChapterCatalog = new ManualChapterCatalogService(factory);
        ChapterImports = new ManualChapterImportService(factory);
        Import = new ImportService(factory, Assets, Library);
        Ai = new AiService(factory, Settings, Manuals, chatClients, paths.AiLogsDir);
        Labels = new LabelService(factory);
        Profile = new ProfileValueService(Manuals, Library, Machines);
        Fields = new ManualFieldService(factory);
        Hmi = new HmiService(factory, Settings, Manuals, Labels, Assets);
        SeedDirectory = SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory);
        Backups = new BackupService(paths, factory, Desktop.AppInfo.Version);
        // Before migrations touch the database.
        try
        {
            Backups.AutoBackup(DateTime.Now);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            AppLog.For("Backup").LogWarning(ex, "自动备份失败");
        }
        SeedImported = DataBootstrap.Initialize(paths, factory, Assets, SeedDirectory);
        Diagnostics = new DiagnosticsService(paths, factory, Desktop.AppInfo.Version);
        LibraryPack = new LibraryPackService(factory, Assets, Desktop.AppInfo.Version);

        var log = AppLog.For("App");
        foreach (var line in Diagnostics.Describe())
            log.LogInformation("{Line}", line);
        try
        {
            AiTranscriptRecorder.Cleanup(paths.AiLogsDir, DateTime.Today);
        }
        catch (IOException ex)
        {
            log.LogWarning(ex, "清理旧的 AI 原文记录失败");
        }
    }

    public AppPaths Paths { get; }
    public AssetStore Assets { get; }
    public AssetGarbageCollector AssetGc { get; }
    public SettingsService Settings { get; }
    public LibraryService Library { get; }
    public MachineService Machines { get; }
    public ManualService Manuals { get; }
    public SixChapterManualService SixChapterManuals { get; }
    public ManualChapterCatalogService ChapterCatalog { get; }
    public ManualChapterImportService ChapterImports { get; }
    public LabelService Labels { get; }
    public ProfileValueService Profile { get; }
    public ManualFieldService Fields { get; }
    public ImportService Import { get; }
    public AiService Ai { get; }
    public HmiService Hmi { get; }
    public DiagnosticsService Diagnostics { get; }
    public LibraryPackService LibraryPack { get; }
    public BackupService Backups { get; }

    /// <summary>Loaded on first use (the OCR model takes a few seconds to load).</summary>
    public IOcrEngine Ocr => OcrOverride ?? _ocr.Value;

    /// <summary>Replaces the local PaddleOCR engine in isolated tests.</summary>
    internal IOcrEngine? OcrOverride { get; set; }

    public string? SeedDirectory { get; }
    public bool SeedImported { get; }
    public IDialogService Dialogs { get; set; } = null!;

    public string Author => Settings.Get(SettingKeys.Author) is { Length: > 0 } author ? author : Environment.UserName;

    /// <param name="chatClients">Replaces the OpenAI-compatible client, for tests.</param>
    public static AppServices Create(Func<AiOptions, IChatClient>? chatClients = null) => new(AppPaths.Default(), chatClients);

    public void Dispose()
    {
        if (_ocr.IsValueCreated)
            _ocr.Value.Dispose();
    }
}
