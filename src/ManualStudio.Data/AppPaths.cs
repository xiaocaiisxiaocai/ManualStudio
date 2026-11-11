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
    }
}
