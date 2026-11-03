using ManualStudio.Core.Json;
using ManualStudio.Core.Model;
using ManualStudio.Data.Translation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ManualStudio.Data;

public sealed partial class ManualStudioDbContext(DbContextOptions<ManualStudioDbContext> options) : DbContext(options)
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
    public DbSet<Term> Terms => Set<Term>();
    public DbSet<TranslationEntry> Translations => Set<TranslationEntry>();
    public DbSet<TranslationJobRow> TranslationJobs => Set<TranslationJobRow>();
    public DbSet<MachineDocument> MachineDocuments => Set<MachineDocument>();

    public static DbContextOptions<ManualStudioDbContext> CreateOptions(string databasePath) =>
        new DbContextOptionsBuilder<ManualStudioDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options;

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
            e.Property(x => x.Nodes).HasJson();
        });

        model.Entity<Manual>(e =>
        {
            e.HasOne(x => x.Machine).WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Nodes).WithOne().HasForeignKey(x => x.ManualId).OnDelete(DeleteBehavior.Cascade);
            e.Ignore(x => x.Roots);
        });

        model.Entity<ManualNode>(e =>
        {
            e.HasOne(x => x.Parent).WithMany(x => x.Children).HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.ModuleId);
            e.Property(x => x.Kind).HasConversion<string>();
            e.Property(x => x.Mode).HasConversion<string>();
            e.Ignore(x => x.OrderedChildren);
        });

        model.Entity<ManualSnapshot>(e =>
            e.HasOne<Manual>().WithMany().HasForeignKey(x => x.ManualId).OnDelete(DeleteBehavior.Cascade));

        model.Entity<AppSetting>(e => e.HasKey(x => x.Key));

        model.Entity<LabelEntry>(e =>
        {
            e.HasIndex(x => x.Label);
            e.Property(x => x.Kind).HasConversion<string>();
            e.Property(x => x.Scope).HasConversion<string>();
            e.Property(x => x.Aliases).HasJson();
            e.Property(x => x.History).HasJson();
        });

        model.Entity<LabelPattern>(e => e.Property(x => x.Kind).HasConversion<string>());

        model.Entity<Term>(e =>
        {
            e.HasIndex(x => x.Source);
            e.Property(x => x.Aliases).HasJson();
            e.Property(x => x.Translations).HasJson();
            e.Property(x => x.Definitions).HasJson();
            e.Ignore(x => x.SourceForms);
        });

        model.Entity<TranslationJobRow>(e =>
        {
            e.HasIndex(x => new { x.ManualId, x.CreatedAtUtc });
            e.HasIndex(x => x.Status);
        });

        model.Entity<TranslationEntry>(e =>
        {
            e.HasIndex(x => new { x.SourceHash, x.Language }).IsUnique();
            e.HasIndex(x => x.Language);
            e.Property(x => x.Status).HasConversion<string>();
        });

        model.Entity<MachineDocument>(e =>
        {
            e.HasOne<Machine>().WithMany().HasForeignKey(x => x.MachineId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Kind).HasConversion<string>();
        });

        ConfigureAutomation(model);
        ConfigureKnowledge(model);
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

/// <summary>Used by <c>dotnet ef</c> at design time only.</summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<ManualStudioDbContext>
{
    public ManualStudioDbContext CreateDbContext(string[] args) =>
        new(ManualStudioDbContext.CreateOptions(Path.Combine(Path.GetTempPath(), "manualstudio-design.db")));
}
