namespace ManualStudio.Data;

/// <summary>Location of the database, images, exports and logs. Override with the MANUALSTUDIO_DATA environment variable.</summary>
public sealed class AppPaths(string root)
{
    public const string RootVariable = "MANUALSTUDIO_DATA";

    public string Root { get; } = root;
    public string DatabasePath => Path.Combine(Root, "manualstudio.db");
    public string AssetsDir => Path.Combine(Root, "assets");
    public string ExportsDir => Path.Combine(Root, "exports");
    public string LogsDir => Path.Combine(Root, "logs");

    /// <summary>Automatic daily database backups.</summary>
    public string BackupsDir => Path.Combine(Root, "backups");

    /// <summary>Durable automation sources, staging, review artifacts and publication recovery material.</summary>
    public string WorkflowDir => Path.Combine(Root, "workflow");
    public string SourcesDir => Path.Combine(WorkflowDir, "sources");
    public string StagingDir => Path.Combine(WorkflowDir, "staging");
    public string PublicationsDir => Path.Combine(WorkflowDir, "publications");
    public string BlobsDir => Path.Combine(WorkflowDir, "blobs");

    /// <summary>Full AI requests and replies, one file per request, kept for <see cref="Diagnostics.AiTranscriptRecorder.RetainedDays"/> days.</summary>
    public string AiLogsDir => Path.Combine(LogsDir, "ai");

    public static AppPaths Default()
    {
        var root = Environment.GetEnvironmentVariable(RootVariable);
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ManualStudio");
        return new AppPaths(root);
    }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(AssetsDir);
        Directory.CreateDirectory(ExportsDir);
        Directory.CreateDirectory(LogsDir);
        Directory.CreateDirectory(SourcesDir);
        Directory.CreateDirectory(StagingDir);
        Directory.CreateDirectory(PublicationsDir);
        Directory.CreateDirectory(BlobsDir);
    }
}
