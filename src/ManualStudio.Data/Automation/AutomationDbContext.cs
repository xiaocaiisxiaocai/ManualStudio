using ManualStudio.Core.Model;
using ManualStudio.Data.Automation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ManualStudio.Data;

public sealed partial class ManualStudioDbContext
{
    public DbSet<WorkPackageRow> WorkPackages => Set<WorkPackageRow>();
    public DbSet<AutomationRunRow> AutomationRuns => Set<AutomationRunRow>();
    public DbSet<StepExecutionRow> StepExecutions => Set<StepExecutionRow>();
    public DbSet<ToolInvocationRow> ToolInvocations => Set<ToolInvocationRow>();
    public DbSet<WorkflowCheckpointRow> WorkflowCheckpoints => Set<WorkflowCheckpointRow>();
    public DbSet<TaskEventRow> TaskEvents => Set<TaskEventRow>();
    public DbSet<OutputRootRow> OutputRoots => Set<OutputRootRow>();
    public DbSet<SourceArtifactRow> SourceArtifacts => Set<SourceArtifactRow>();
    public DbSet<SourceRevisionRow> SourceRevisions => Set<SourceRevisionRow>();
    public DbSet<SourceBlobRow> SourceBlobs => Set<SourceBlobRow>();
    public DbSet<EvidenceItemRow> EvidenceItems => Set<EvidenceItemRow>();
    public DbSet<AutomationDraftRow> AutomationDrafts => Set<AutomationDraftRow>();
    public DbSet<DraftRevisionRow> DraftRevisions => Set<DraftRevisionRow>();
    public DbSet<ReviewPackageRow> ReviewPackages => Set<ReviewPackageRow>();
    public DbSet<ReviewOperationDecisionRow> ReviewOperationDecisions => Set<ReviewOperationDecisionRow>();
    public DbSet<ManualFinalApprovalRow> ManualFinalApprovals => Set<ManualFinalApprovalRow>();
    public DbSet<ManualApprovalRevocationRow> ManualApprovalRevocations => Set<ManualApprovalRevocationRow>();
    public DbSet<HumanVerifiedAssertionRow> HumanVerifiedAssertions => Set<HumanVerifiedAssertionRow>();
    public DbSet<PublicationAttemptRow> PublicationAttempts => Set<PublicationAttemptRow>();
    public DbSet<PublicationArtifactRow> PublicationArtifacts => Set<PublicationArtifactRow>();
    public DbSet<PublicationSnapshotLinkRow> PublicationSnapshotLinks => Set<PublicationSnapshotLinkRow>();

    private void ConfigureAutomation(ModelBuilder model)
    {
        model.Entity<WorkPackageRow>(e =>
        {
            e.HasIndex(x => x.Status);
            e.HasOne<OutputRootRow>().WithMany().HasForeignKey(x => x.OutputRootId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<AutomationRunRow>(e =>
        {
            e.HasIndex(x => new { x.WorkPackageId, x.Generation }).IsUnique();
            e.HasOne<WorkPackageRow>().WithMany().HasForeignKey(x => x.WorkPackageId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<StepExecutionRow>(e =>
        {
            e.HasIndex(x => new { x.RunId, x.StepKey, x.InputHash, x.AttemptNo }).IsUnique();
            e.HasOne<AutomationRunRow>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<ToolInvocationRow>(e =>
        {
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.HasIndex(x => new { x.RunId, x.ToolName });
            e.HasOne<AutomationRunRow>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<StepExecutionRow>().WithMany().HasForeignKey(x => x.StepId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<WorkflowCheckpointRow>(e =>
        {
            e.HasIndex(x => new { x.RunId, x.Sequence }).IsUnique();
            e.HasOne<AutomationRunRow>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<TaskEventRow>(e =>
        {
            e.HasIndex(x => new { x.WorkPackageId, x.Sequence }).IsUnique();
            e.HasOne<WorkPackageRow>().WithMany().HasForeignKey(x => x.WorkPackageId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<OutputRootRow>(e => e.HasIndex(x => x.AuthorizedPath).IsUnique());

        model.Entity<SourceArtifactRow>(e =>
        {
            e.HasIndex(x => x.WorkPackageId);
            e.HasOne<WorkPackageRow>().WithMany().HasForeignKey(x => x.WorkPackageId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<SourceBlobRow>(e => e.HasKey(x => x.Hash));

        model.Entity<SourceRevisionRow>(e =>
        {
            e.HasIndex(x => new { x.SourceArtifactId, x.RevisionNo }).IsUnique();
            e.HasIndex(x => new { x.SourceArtifactId, x.BlobHash }).IsUnique();
            e.HasOne<SourceArtifactRow>().WithMany().HasForeignKey(x => x.SourceArtifactId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<SourceBlobRow>().WithMany().HasForeignKey(x => x.BlobHash).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<EvidenceItemRow>(e =>
        {
            e.HasIndex(x => x.SourceRevisionId);
            e.HasIndex(x => new { x.FactKind, x.SemanticRole });
            e.HasOne<SourceRevisionRow>().WithMany().HasForeignKey(x => x.SourceRevisionId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<AutomationDraftRow>(e =>
        {
            e.HasIndex(x => x.WorkPackageId).IsUnique();
            e.HasOne<WorkPackageRow>().WithMany().HasForeignKey(x => x.WorkPackageId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<DraftRevisionRow>(e =>
        {
            e.HasIndex(x => new { x.DraftId, x.RevisionNo }).IsUnique();
            e.HasOne<AutomationDraftRow>().WithMany().HasForeignKey(x => x.DraftId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AutomationRunRow>().WithMany().HasForeignKey(x => x.CreatedByRunId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<ReviewPackageRow>(e =>
        {
            e.HasIndex(x => x.PackageHash).IsUnique();
            e.HasIndex(x => x.DraftRevisionId);
            e.HasOne<DraftRevisionRow>().WithMany().HasForeignKey(x => x.DraftRevisionId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<ReviewOperationDecisionRow>(e =>
        {
            e.HasIndex(x => x.ReviewPackageId);
            e.HasOne<ReviewPackageRow>().WithMany().HasForeignKey(x => x.ReviewPackageId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ReviewOperationDecisionRow>().WithMany().HasForeignKey(x => x.CarriedFromDecisionId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<ManualFinalApprovalRow>(e =>
        {
            e.HasIndex(x => x.ReviewPackageId);
            e.HasOne<ReviewPackageRow>().WithMany().HasForeignKey(x => x.ReviewPackageId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<ManualApprovalRevocationRow>(e =>
        {
            e.HasIndex(x => x.ApprovalId).IsUnique();
            e.HasOne<ManualFinalApprovalRow>().WithMany().HasForeignKey(x => x.ApprovalId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<HumanVerifiedAssertionRow>(e =>
        {
            e.HasIndex(x => x.ReviewPackageId);
            e.HasOne<ReviewPackageRow>().WithMany().HasForeignKey(x => x.ReviewPackageId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ReviewOperationDecisionRow>().WithMany().HasForeignKey(x => x.ReviewOperationDecisionId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<PublicationAttemptRow>(e =>
        {
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.HasIndex(x => new { x.ReviewPackageId, x.Status });
            e.HasOne<ReviewPackageRow>().WithMany().HasForeignKey(x => x.ReviewPackageId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ManualFinalApprovalRow>().WithMany().HasForeignKey(x => x.ManualFinalApprovalId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<PublicationArtifactRow>(e =>
        {
            e.HasIndex(x => new { x.AttemptId, x.Language, x.Format }).IsUnique();
            e.HasOne<PublicationAttemptRow>().WithMany().HasForeignKey(x => x.AttemptId).OnDelete(DeleteBehavior.Cascade);
            e.ToTable("PublicationArtifacts", t => t.HasCheckConstraint(
                "CK_PublicationArtifact_ExpectedExisting",
                "(ExpectedExistingState = 'Absent' AND ExpectedExistingHash IS NULL) OR " +
                "(ExpectedExistingState = 'Present' AND length(ExpectedExistingHash) = 64 AND ExpectedExistingHash NOT GLOB '*[^0-9a-f]*')"));
        });

        model.Entity<PublicationSnapshotLinkRow>(e =>
        {
            e.HasKey(x => new { x.AttemptId, x.ManualSnapshotId });
            e.HasOne<PublicationAttemptRow>().WithMany().HasForeignKey(x => x.AttemptId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<ManualSnapshot>().WithMany().HasForeignKey(x => x.ManualSnapshotId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
