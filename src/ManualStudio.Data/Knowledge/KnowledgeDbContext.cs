using ManualStudio.Data.Automation;
using ManualStudio.Data.Knowledge;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ManualStudio.Data;

public sealed partial class ManualStudioDbContext
{
    public DbSet<KnowledgeImportRunRow> KnowledgeImportRuns => Set<KnowledgeImportRunRow>();
    public DbSet<KnowledgeCandidateGroupRow> KnowledgeCandidateGroups => Set<KnowledgeCandidateGroupRow>();
    public DbSet<KnowledgeCandidateRow> KnowledgeCandidates => Set<KnowledgeCandidateRow>();
    public DbSet<KnowledgeCandidateDecisionRow> KnowledgeCandidateDecisions => Set<KnowledgeCandidateDecisionRow>();
    public DbSet<KnowledgeEntryRow> KnowledgeEntries => Set<KnowledgeEntryRow>();
    public DbSet<KnowledgeEntryRevisionRow> KnowledgeEntryRevisions => Set<KnowledgeEntryRevisionRow>();
    public DbSet<KnowledgeEvidenceBindingRow> KnowledgeEvidenceBindings => Set<KnowledgeEvidenceBindingRow>();
    public DbSet<KnowledgeReleaseRow> KnowledgeReleases => Set<KnowledgeReleaseRow>();
    public DbSet<KnowledgeReleaseEntryRow> KnowledgeReleaseEntries => Set<KnowledgeReleaseEntryRow>();
    public DbSet<KnowledgeChannelRow> KnowledgeChannels => Set<KnowledgeChannelRow>();
    public DbSet<KnowledgeReleasePreviewRow> KnowledgeReleasePreviews => Set<KnowledgeReleasePreviewRow>();
    public DbSet<KnowledgeReleaseApprovalRow> KnowledgeReleaseApprovals => Set<KnowledgeReleaseApprovalRow>();
    public DbSet<KnowledgeApprovalRevocationRow> KnowledgeApprovalRevocations => Set<KnowledgeApprovalRevocationRow>();
    public DbSet<ElementKnowledgeBindingRow> ElementKnowledgeBindings => Set<ElementKnowledgeBindingRow>();

    private void ConfigureKnowledge(ModelBuilder model)
    {
        model.Entity<KnowledgeImportRunRow>(e =>
        {
            e.HasIndex(x => new { x.SourceArtifactId, x.SourceHash, x.ParserVersion }).IsUnique();
            e.HasOne<SourceArtifactRow>().WithMany().HasForeignKey(x => x.SourceArtifactId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<SourceRevisionRow>().WithMany().HasForeignKey(x => x.SourceRevisionId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<KnowledgeCandidateGroupRow>(e =>
        {
            e.HasIndex(x => new { x.GroupKind, x.LabelKey }).IsUnique();
            e.ToTable("KnowledgeCandidateGroups", t => t.HasCheckConstraint(
                "CK_KnowledgeCandidateGroup_LabelKey", "length(trim(LabelKey)) > 0"));
        });

        model.Entity<KnowledgeCandidateRow>(e =>
        {
            e.HasIndex(x => x.Fingerprint).IsUnique();
            e.HasIndex(x => new { x.GroupId, x.ContextKey });
            e.HasIndex(x => new { x.LabelKey, x.Status });
            e.HasOne<KnowledgeCandidateGroupRow>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<KnowledgeImportRunRow>().WithMany().HasForeignKey(x => x.ImportRunId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<KnowledgeCandidateDecisionRow>(e =>
        {
            e.HasIndex(x => x.CandidateGroupId);
            e.HasOne<KnowledgeCandidateGroupRow>().WithMany().HasForeignKey(x => x.CandidateGroupId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<KnowledgeCandidateRow>().WithMany().HasForeignKey(x => x.CandidateId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<KnowledgeEntryRow>(e =>
        {
            e.HasIndex(x => x.LegacyLabelEntryId).IsUnique().HasFilter("LegacyLabelEntryId IS NOT NULL");
            e.HasIndex(x => x.LegacyPatternId).IsUnique().HasFilter("LegacyPatternId IS NOT NULL");
        });

        model.Entity<KnowledgeEntryRevisionRow>(e =>
        {
            e.HasIndex(x => new { x.EntryId, x.RevisionNo }).IsUnique();
            e.HasIndex(x => new { x.LabelKey, x.ScopeOwnerKey });
            e.HasOne<KnowledgeEntryRow>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable("KnowledgeEntryRevisions", t => t.HasCheckConstraint(
                "CK_KnowledgeEntryRevision_ScopeOwner",
                "length(trim(ScopeOwnerKey)) > 0 AND (ScopeOwnerKey = 'builtin' OR ScopeOwnerKey LIKE 'series:%' OR ScopeOwnerKey LIKE 'machine:%')"));
        });

        model.Entity<KnowledgeEvidenceBindingRow>(e =>
        {
            e.HasKey(x => new { x.EntryRevisionId, x.EvidenceId, x.Role });
            e.HasOne<KnowledgeEntryRevisionRow>().WithMany().HasForeignKey(x => x.EntryRevisionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<EvidenceItemRow>().WithMany().HasForeignKey(x => x.EvidenceId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<KnowledgeCandidateDecisionRow>().WithMany().HasForeignKey(x => x.KnowledgeCandidateDecisionId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<KnowledgeReleaseRow>(e =>
        {
            e.HasIndex(x => x.Version).IsUnique();
            e.HasOne<KnowledgeReleaseRow>().WithMany().HasForeignKey(x => x.ParentReleaseId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<KnowledgeReleaseApprovalRow>().WithMany().HasForeignKey(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<KnowledgeReleaseEntryRow>(e =>
        {
            e.HasKey(x => new { x.ReleaseId, x.EntryId });
            e.HasOne<KnowledgeReleaseRow>().WithMany().HasForeignKey(x => x.ReleaseId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<KnowledgeEntryRow>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<KnowledgeEntryRevisionRow>().WithMany().HasForeignKey(x => x.EntryRevisionId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<KnowledgeChannelRow>(e =>
        {
            e.HasKey(x => x.Name);
            e.HasOne<KnowledgeReleaseRow>().WithMany().HasForeignKey(x => x.ActiveReleaseId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<KnowledgeReleasePreviewRow>(e => e.HasIndex(x => x.Status));

        model.Entity<KnowledgeReleaseApprovalRow>(e =>
        {
            e.HasIndex(x => x.PreviewId).IsUnique();
            e.HasOne<KnowledgeReleasePreviewRow>().WithMany().HasForeignKey(x => x.PreviewId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<KnowledgeApprovalRevocationRow>(e =>
        {
            e.HasIndex(x => x.ApprovalId).IsUnique();
            e.HasOne<KnowledgeReleaseApprovalRow>().WithMany().HasForeignKey(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<ElementKnowledgeBindingRow>(e =>
        {
            // A library module can be referenced by several chapters; the same block/element GUID then appears in more than
            // one node of the same revision. The binding identity is the element *instance*, so the node and block are part
            // of the unique key.
            e.HasIndex(x => new { x.DraftRevisionId, x.NodeKey, x.BlockId, x.ElementId }).IsUnique();
            e.HasIndex(x => new { x.DraftRevisionId, x.NodeKey });
            e.HasOne<DraftRevisionRow>().WithMany().HasForeignKey(x => x.DraftRevisionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<KnowledgeReleaseRow>().WithMany().HasForeignKey(x => x.KnowledgeReleaseId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<KnowledgeEntryRevisionRow>().WithMany().HasForeignKey(x => x.EntryRevisionId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
