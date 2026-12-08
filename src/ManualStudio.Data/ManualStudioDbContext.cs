using System.Data.Common;
using ManualStudio.Core.Diagnostics;
using ManualStudio.Core.Json;
using ManualStudio.Core.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Logging;

namespace ManualStudio.Data;

public sealed class ManualStudioDbContext(DbContextOptions<ManualStudioDbContext> options) : DbContext(options)
{
    public DbSet<ProductSeries> Series => Set<ProductSeries>();
    public DbSet<Machine> Machines => Set<Machine>();
    public DbSet<Module> Modules => Set<Module>();
    public DbSet<ModuleRevision> ModuleRevisions => Set<ModuleRevision>();
    public DbSet<ManualTemplate> Templates => Set<ManualTemplate>();
    public DbSet<Manual> Manuals => Set<Manual>();
    public DbSet<ManualNode> ManualNodes => Set<ManualNode>();
    public DbSet<ManualSnapshot> Snapshots => Set<ManualSnapshot>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();
    public DbSet<LabelEntry> LabelEntries => Set<LabelEntry>();
    public DbSet<LabelPattern> LabelPatterns => Set<LabelPattern>();
    public DbSet<MachineDocument> MachineDocuments => Set<MachineDocument>();

    public static DbContextOptions<ManualStudioDbContext> CreateOptions(string databasePath) =>
        new DbContextOptionsBuilder<ManualStudioDbContext>()
            .UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = databasePath }.ToString())
            .AddInterceptors(SqlitePragmaInterceptor.Instance, SqliteImmediateTransactionInterceptor.Instance)
            .Options;

    /// <summary>Switches the SQLite database file into WAL journal mode (persistent in the database header) and applies synchronous=NORMAL only when WAL is active.</summary>
    public static void ConfigureWal(ManualStudioDbContext db)
    {
        var conn = db.Database.GetDbConnection();
        var shouldClose = conn.State != System.Data.ConnectionState.Open;
        if (shouldClose)
            db.Database.OpenConnection();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode = WAL;";
            var mode = Convert.ToString(cmd.ExecuteScalar())?.Trim();
            if (string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                cmd.CommandText = "PRAGMA synchronous = NORMAL;";
                cmd.ExecuteNonQuery();
            }
            else
            {
                AppLog.For("Data").LogWarning("SQLite 未进入 WAL 模式（当前为 {Mode}），保持默认同步级别以保证崩溃安全", mode ?? "未知");
            }
        }
        finally
        {
            if (shouldClose)
                db.Database.CloseConnection();
        }
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<ProductSeries>(e => e.HasIndex(x => x.Name).IsUnique());

        model.Entity<Machine>(e =>
        {
            e.HasIndex(x => x.Code).IsUnique();
            e.HasOne(x => x.Series).WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.BaseMachine).WithMany().HasForeignKey(x => x.BaseMachineId).OnDelete(DeleteBehavior.SetNull);
            e.Property(x => x.Variables).HasJson();
            e.Property(x => x.Features).HasJson();
            e.Property(x => x.Mechanisms).HasJson();
        });

        model.Entity<Module>(e =>
        {
            e.HasIndex(x => x.Key);
            e.HasIndex(x => x.Type);
            e.HasIndex(x => new { x.Scope, x.MachineId });
            e.HasIndex(x => x.SeriesId);
            e.HasIndex(x => x.MachineId);
            e.HasIndex(x => x.BaseModuleId);
            e.HasOne<ProductSeries>().WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Machine>().WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Module>().WithMany().HasForeignKey(x => x.BaseModuleId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Type).HasConversion<string>();
            e.Property(x => x.Scope).HasConversion<string>();
            e.Property(x => x.Blocks).HasJson();
            e.Property(x => x.Condition).HasJson();
        });

        model.Entity<ModuleRevision>(e =>
        {
            e.HasIndex(x => new { x.ModuleId, x.Version }).IsUnique();
            e.HasOne<Module>().WithMany().HasForeignKey(x => x.ModuleId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Blocks).HasJson();
            e.Property(x => x.Condition).HasJson();
        });

        model.Entity<ManualTemplate>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.HasIndex(x => x.SeriesId);
            e.HasOne<ProductSeries>().WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.SetNull);
            e.Property(x => x.Nodes).HasJson();
        });

        model.Entity<Manual>(e =>
        {
            e.HasOne(x => x.Machine).WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ManualTemplate>().WithMany().HasForeignKey(x => x.TemplateId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => x.TemplateId);
            e.HasMany(x => x.Nodes).WithOne().HasForeignKey(x => x.ManualId).OnDelete(DeleteBehavior.Cascade);
            e.Ignore(x => x.Roots);
        });

        model.Entity<ManualNode>(e =>
        {
            e.HasOne(x => x.Parent).WithMany(x => x.Children).HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Module>().WithMany().HasForeignKey(x => x.ModuleId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.ModuleId);
            e.HasIndex(x => new { x.ManualId, x.ParentId, x.SortOrder });
            e.Property(x => x.Kind).HasConversion<string>();
            e.Property(x => x.Mode).HasConversion<string>();
            e.Ignore(x => x.OrderedChildren);
        });

        model.Entity<ManualSnapshot>(e =>
        {
            e.HasOne<Manual>().WithMany().HasForeignKey(x => x.ManualId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ManualId, x.CreatedAt });
        });

        model.Entity<AppSetting>(e => e.HasKey(x => x.Key));

        model.Entity<LabelEntry>(e =>
        {
            e.HasIndex(x => x.Label);
            e.HasIndex(x => new { x.Scope, x.MachineId });
            e.HasIndex(x => x.SeriesId);
            e.HasIndex(x => x.MachineId);
            e.HasOne<ProductSeries>().WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Machine>().WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Kind).HasConversion<string>();
            e.Property(x => x.Scope).HasConversion<string>();
            e.Property(x => x.Aliases).HasJson();
            e.Property(x => x.History).HasJson();
        });

        model.Entity<LabelPattern>(e => e.Property(x => x.Kind).HasConversion<string>());

        model.Entity<MachineDocument>(e =>
        {
            e.HasOne<Machine>().WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Kind).HasConversion<string>();
        });
    }
}

internal static class JsonColumnExtensions
{
    /// <summary>Stores the property as a JSON text column; change tracking compares serialized forms.</summary>
    public static PropertyBuilder<T> HasJson<T>(this PropertyBuilder<T> property)
    {
        var comparer = new ValueComparer<T>(
            (a, b) => ManualJson.Serialize(a, false) == ManualJson.Serialize(b, false),
            v => ManualJson.Serialize(v, false).GetHashCode(),
            v => ManualJson.Deserialize<T>(ManualJson.Serialize(v, false)));
        property.HasConversion(
            v => ManualJson.Serialize(v, false),
            v => ManualJson.Deserialize<T>(v),
            comparer);
        return property;
    }
}

/// <summary>Ensures every SQLite connection enforces foreign keys and waits through short write contention.</summary>
internal sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
{
    public static SqlitePragmaInterceptor Instance { get; } = new();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        command.ExecuteNonQuery();
        command.CommandText = "PRAGMA journal_mode;";
        if (string.Equals(Convert.ToString(command.ExecuteScalar())?.Trim(), "wal", StringComparison.OrdinalIgnoreCase))
        {
            command.CommandText = "PRAGMA synchronous = NORMAL;";
            command.ExecuteNonQuery();
        }
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = "PRAGMA journal_mode;";
        if (string.Equals(Convert.ToString(await command.ExecuteScalarAsync(cancellationToken))?.Trim(), "wal", StringComparison.OrdinalIgnoreCase))
        {
            command.CommandText = "PRAGMA synchronous = NORMAL;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}

/// <summary>
/// Starts EF Core SQLite transactions with <c>BEGIN IMMEDIATE</c> (<c>deferred: false</c>) so concurrent writers
/// honor <c>PRAGMA busy_timeout</c> instead of failing immediately with <c>SQLITE_BUSY</c> on read-to-write upgrades.
/// </summary>
internal sealed class SqliteImmediateTransactionInterceptor : DbTransactionInterceptor
{
    public static SqliteImmediateTransactionInterceptor Instance { get; } = new();

    public override InterceptionResult<DbTransaction> TransactionStarting(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
    {
        if (!result.HasResult && connection is Microsoft.Data.Sqlite.SqliteConnection sqlite)
            return InterceptionResult<DbTransaction>.SuppressWithResult(sqlite.BeginTransaction(eventData.IsolationLevel, deferred: false));
        return result;
    }

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        if (!result.HasResult && connection is Microsoft.Data.Sqlite.SqliteConnection sqlite)
            return new ValueTask<InterceptionResult<DbTransaction>>(
                InterceptionResult<DbTransaction>.SuppressWithResult(sqlite.BeginTransaction(eventData.IsolationLevel, deferred: false)));
        return new ValueTask<InterceptionResult<DbTransaction>>(result);
    }
}

/// <summary>Used by <c>dotnet ef</c> at design time only.</summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<ManualStudioDbContext>
{
    public ManualStudioDbContext CreateDbContext(string[] args) =>
        new(ManualStudioDbContext.CreateOptions(Path.Combine(Path.GetTempPath(), "manualstudio-design.db")));
}
