using ManualStudio.AI;
using ManualStudio.Automation.Runtime;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Data;
using ManualStudio.Data.Automation;
using ManualStudio.Data.Diagnostics;
using ManualStudio.Data.Knowledge;
using ManualStudio.Data.Publication;
using ManualStudio.Data.Seed;
using ManualStudio.Data.Services;
using ManualStudio.Data.Translation;
using ManualStudio.Ocr;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Desktop.Services;

/// <summary>Application-wide services, created once at startup.</summary>
public sealed class AppServices
{
    private readonly Lazy<PaddleOcrEngine> _ocr = new(() => new PaddleOcrEngine());

    private AppServices(AppPaths paths, Func<AiOptions, IChatClient>? chatClients)
    {
        Paths = paths;
        var factory = new DataContextFactory(paths);
        Assets = new AssetStore(paths);
        Settings = new SettingsService(factory);
        Library = new LibraryService(factory);
        Machines = new MachineService(factory);
        Manuals = new ManualService(factory, Settings, Assets);
        Import = new ImportService(factory, Assets, Library);
        Terms = new TermService(factory);
        Translation = new TranslationService(factory, Settings);
        Ai = new AiService(factory, Settings, Manuals, chatClients, paths.AiLogsDir);
        // 整份翻译作业：一次提交一个作业、单一术语表、单一输出；合规检查未配置模型时明确记 Unavailable。
        TranslationJobs = new TranslationJobService(factory, Manuals, Translation,
            new ServiceTranslationRunner(Translation), new AiTranslationSafetyChecker(Ai),
            new GoogleDocumentTranslationEngine(Manuals, Translation, Assets));
        WorkflowBlobs = new WorkflowBlobStore(paths);
        AutomationTasks = new TaskStore(factory);
        Sources = new SourceStore(factory, paths);
        KnowledgeImport = new KnowledgeImportService(factory, Sources);
        KnowledgeReleases = new KnowledgeReleaseService(factory, WorkflowBlobs);
        // 已发布的知识版本是释义查询的唯一权威，兼容表只在没有活动版本时使用（见 LabelService.Matcher）。
        Labels = new LabelService(factory);
        Hmi = new HmiService(factory, Settings, Manuals, Labels, Assets);
        DraftBuilds = new DraftBuildService(factory, KnowledgeReleases);
        WorkflowEngine = new FrameworkWorkflowAdapter(Path.Combine(paths.WorkflowDir, "framework-checkpoints"));
        Assistant = new AiWorkflowAssistant(Ai, Translation);
        Automation = new AutomationRuntime(factory, paths, KnowledgeReleases, DraftBuilds, WorkflowEngine, Assistant);
        Review = new ReviewPublicationService(factory, paths, WorkflowBlobs, DraftBuilds);
        SeedDirectory = SeedImporter.LocateSeedDirectory(AppContext.BaseDirectory);
        Backups = new BackupService(paths, factory, Desktop.AppInfo.Version);
        // Before migrations touch the database.
        try
        {
            Backups.AutoBackup(DateTime.Now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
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
    public SettingsService Settings { get; }
    public LibraryService Library { get; }
    public MachineService Machines { get; }
    public ManualService Manuals { get; }
    public LabelService Labels { get; }
    public ImportService Import { get; }
    public TermService Terms { get; }
    public TranslationService Translation { get; }
    public TranslationJobService TranslationJobs { get; }
    public AiService Ai { get; }
    public HmiService Hmi { get; }
    public DiagnosticsService Diagnostics { get; }
    public LibraryPackService LibraryPack { get; }
    public BackupService Backups { get; }
    public WorkflowBlobStore WorkflowBlobs { get; }
    public TaskStore AutomationTasks { get; }
    public SourceStore Sources { get; }
    public KnowledgeImportService KnowledgeImport { get; }
    public KnowledgeReleaseService KnowledgeReleases { get; }
    public DraftBuildService DraftBuilds { get; }
    public AutomationRuntime Automation { get; }
    public FrameworkWorkflowAdapter WorkflowEngine { get; }
    public AiWorkflowAssistant Assistant { get; }
    public ReviewPublicationService Review { get; }

    /// <summary>Loaded on first use (the OCR model takes a few seconds to load).</summary>
    public IOcrEngine Ocr => _ocr.Value;

    public string? SeedDirectory { get; }
    public bool SeedImported { get; }
    public IDialogService Dialogs { get; set; } = null!;

    public string Author => Settings.Get(SettingKeys.Author) is { Length: > 0 } author ? author : Environment.UserName;

    /// <param name="chatClients">Replaces the OpenAI-compatible client, for tests.</param>
    public static AppServices Create(Func<AiOptions, IChatClient>? chatClients = null) => new(AppPaths.Default(), chatClients);
}
