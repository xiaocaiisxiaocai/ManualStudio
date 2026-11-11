using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ManualStudio.Data.Migrations
{
    /// <inheritdoc />
    public partial class RemoveTranslationAndAutomation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ElementKnowledgeBindings");

            migrationBuilder.DropTable(
                name: "HumanVerifiedAssertions");

            migrationBuilder.DropTable(
                name: "KnowledgeApprovalRevocations");

            migrationBuilder.DropTable(
                name: "KnowledgeChannels");

            migrationBuilder.DropTable(
                name: "KnowledgeEvidenceBindings");

            migrationBuilder.DropTable(
                name: "KnowledgeReleaseEntries");

            migrationBuilder.DropTable(
                name: "ManualApprovalRevocations");

            migrationBuilder.DropTable(
                name: "PublicationArtifacts");

            migrationBuilder.DropTable(
                name: "PublicationSnapshotLinks");

            migrationBuilder.DropTable(
                name: "TaskEvents");

            migrationBuilder.DropTable(
                name: "ToolInvocations");

            migrationBuilder.DropTable(
                name: "TranslationJobs");

            migrationBuilder.DropTable(
                name: "Translations");

            migrationBuilder.DropTable(
                name: "WorkflowCheckpoints");

            migrationBuilder.DropTable(
                name: "ReviewOperationDecisions");

            migrationBuilder.DropTable(
                name: "EvidenceItems");

            migrationBuilder.DropTable(
                name: "KnowledgeCandidateDecisions");

            migrationBuilder.DropTable(
                name: "KnowledgeEntryRevisions");

            migrationBuilder.DropTable(
                name: "KnowledgeReleases");

            migrationBuilder.DropTable(
                name: "PublicationAttempts");

            migrationBuilder.DropTable(
                name: "StepExecutions");

            migrationBuilder.DropTable(
                name: "KnowledgeCandidates");

            migrationBuilder.DropTable(
                name: "KnowledgeEntries");

            migrationBuilder.DropTable(
                name: "KnowledgeReleaseApprovals");

            migrationBuilder.DropTable(
                name: "ManualFinalApprovals");

            migrationBuilder.DropTable(
                name: "KnowledgeCandidateGroups");

            migrationBuilder.DropTable(
                name: "KnowledgeImportRuns");

            migrationBuilder.DropTable(
                name: "KnowledgeReleasePreviews");

            migrationBuilder.DropTable(
                name: "ReviewPackages");

            migrationBuilder.DropTable(
                name: "SourceRevisions");

            migrationBuilder.DropTable(
                name: "DraftRevisions");

            migrationBuilder.DropTable(
                name: "SourceArtifacts");

            migrationBuilder.DropTable(
                name: "SourceBlobs");

            migrationBuilder.DropTable(
                name: "AutomationDrafts");

            migrationBuilder.DropTable(
                name: "AutomationRuns");

            migrationBuilder.DropTable(
                name: "WorkPackages");

            migrationBuilder.DropTable(
                name: "OutputRoots");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "KnowledgeCandidateGroups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Classification = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    GroupKind = table.Column<string>(type: "TEXT", nullable: false),
                    GroupVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    HasBlockingConflict = table.Column<bool>(type: "INTEGER", nullable: false),
                    LabelKey = table.Column<string>(type: "TEXT", nullable: false),
                    RiskCodesJson = table.Column<string>(type: "TEXT", nullable: false),
                    SuggestedTemplateJson = table.Column<string>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeCandidateGroups", x => x.Id);
                    table.CheckConstraint("CK_KnowledgeCandidateGroup_LabelKey", "length(trim(LabelKey)) > 0");
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ArchivedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    LegacyLabelEntryId = table.Column<int>(type: "INTEGER", nullable: true),
                    LegacyPatternId = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeEntries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeReleasePreviews",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    CandidateDecisionManifestBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    CandidateDecisionManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpectedActiveReleaseId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PreviewHash = table.Column<string>(type: "TEXT", nullable: false),
                    ProposedReleaseManifestBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    ProposedReleaseManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeReleasePreviews", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OutputRoots",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AuthorizedPath = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OutputRoots", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SourceBlobs",
                columns: table => new
                {
                    Hash = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Length = table.Column<long>(type: "INTEGER", nullable: false),
                    MediaType = table.Column<string>(type: "TEXT", nullable: false),
                    RelativePath = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceBlobs", x => x.Hash);
                });

            migrationBuilder.CreateTable(
                name: "TranslationJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    ErrorCode = table.Column<string>(type: "TEXT", nullable: true),
                    LanguagesJson = table.Column<string>(type: "TEXT", nullable: false),
                    ManualId = table.Column<int>(type: "INTEGER", nullable: false),
                    MissingCount = table.Column<int>(type: "INTEGER", nullable: false),
                    OutputHash = table.Column<string>(type: "TEXT", nullable: true),
                    OutputJson = table.Column<string>(type: "TEXT", nullable: true),
                    ReasonsJson = table.Column<string>(type: "TEXT", nullable: true),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    SafetyJson = table.Column<string>(type: "TEXT", nullable: true),
                    SegmentCount = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TranslationJobs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Translations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Language = table.Column<string>(type: "TEXT", nullable: false),
                    Origin = table.Column<string>(type: "TEXT", nullable: true),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    SourceHash = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Text = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Translations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeEntryRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AliasesJson = table.Column<string>(type: "TEXT", nullable: false),
                    ContentHash = table.Column<string>(type: "TEXT", nullable: false),
                    ContextRuleJson = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: false),
                    ElementKind = table.Column<string>(type: "TEXT", nullable: false),
                    EntryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    LabelKey = table.Column<string>(type: "TEXT", nullable: false),
                    Language = table.Column<string>(type: "TEXT", nullable: false),
                    Origin = table.Column<string>(type: "TEXT", nullable: false),
                    ParametersJson = table.Column<string>(type: "TEXT", nullable: true),
                    RawLabel = table.Column<string>(type: "TEXT", nullable: false),
                    RevisionNo = table.Column<int>(type: "INTEGER", nullable: false),
                    ScopeOwnerKey = table.Column<string>(type: "TEXT", nullable: false),
                    VerificationState = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeEntryRevisions", x => x.Id);
                    table.CheckConstraint("CK_KnowledgeEntryRevision_ScopeOwner", "length(trim(ScopeOwnerKey)) > 0 AND (ScopeOwnerKey = 'builtin' OR ScopeOwnerKey LIKE 'series:%' OR ScopeOwnerKey LIKE 'machine:%')");
                    table.ForeignKey(
                        name: "FK_KnowledgeEntryRevisions_KnowledgeEntries_EntryId",
                        column: x => x.EntryId,
                        principalTable: "KnowledgeEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeReleaseApprovals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DecisionManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    ExpectedActiveReleaseId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Origin = table.Column<string>(type: "TEXT", nullable: false),
                    PreviewHash = table.Column<string>(type: "TEXT", nullable: false),
                    PreviewId = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeReleaseApprovals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KnowledgeReleaseApprovals_KnowledgeReleasePreviews_PreviewId",
                        column: x => x.PreviewId,
                        principalTable: "KnowledgeReleasePreviews",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WorkPackages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CurrentDraftRevisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CurrentRunId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CurrentStage = table.Column<string>(type: "TEXT", nullable: false),
                    DataPolicyJson = table.Column<string>(type: "TEXT", nullable: false),
                    LanguagesJson = table.Column<string>(type: "TEXT", nullable: false),
                    LastErrorCode = table.Column<string>(type: "TEXT", nullable: true),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    OutputRootId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    RunGeneration = table.Column<long>(type: "INTEGER", nullable: false),
                    SourceSetHash = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    TargetMachineId = table.Column<int>(type: "INTEGER", nullable: false),
                    TargetSpecJson = table.Column<string>(type: "TEXT", nullable: false),
                    TemplateId = table.Column<int>(type: "INTEGER", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkPackages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkPackages_OutputRoots_OutputRootId",
                        column: x => x.OutputRootId,
                        principalTable: "OutputRoots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeApprovalRevocations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    ApprovalId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeApprovalRevocations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KnowledgeApprovalRevocations_KnowledgeReleaseApprovals_ApprovalId",
                        column: x => x.ApprovalId,
                        principalTable: "KnowledgeReleaseApprovals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeReleases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ApprovalId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    ParentReleaseId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PublishedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    PublishedBy = table.Column<string>(type: "TEXT", nullable: true),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeReleases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KnowledgeReleases_KnowledgeReleaseApprovals_ApprovalId",
                        column: x => x.ApprovalId,
                        principalTable: "KnowledgeReleaseApprovals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_KnowledgeReleases_KnowledgeReleases_ParentReleaseId",
                        column: x => x.ParentReleaseId,
                        principalTable: "KnowledgeReleases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AutomationDrafts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CurrentRevisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    WorkPackageId = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AutomationDrafts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AutomationDrafts_WorkPackages_WorkPackageId",
                        column: x => x.WorkPackageId,
                        principalTable: "WorkPackages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AutomationRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    BudgetJson = table.Column<string>(type: "TEXT", nullable: false),
                    CancelRequestedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CheckpointHeadHash = table.Column<string>(type: "TEXT", nullable: true),
                    CheckpointHeadId = table.Column<string>(type: "TEXT", nullable: true),
                    EndedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    FenceToken = table.Column<long>(type: "INTEGER", nullable: false),
                    Generation = table.Column<long>(type: "INTEGER", nullable: false),
                    LeaseExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LeaseOwner = table.Column<string>(type: "TEXT", nullable: true),
                    PolicyVersion = table.Column<string>(type: "TEXT", nullable: false),
                    ProviderProfileId = table.Column<Guid>(type: "TEXT", nullable: true),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    UsageJson = table.Column<string>(type: "TEXT", nullable: false),
                    WorkPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkflowDefinitionVersion = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AutomationRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AutomationRuns_WorkPackages_WorkPackageId",
                        column: x => x.WorkPackageId,
                        principalTable: "WorkPackages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SourceArtifacts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ArchivedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CurrentRevisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    DisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    LibrarySourceId = table.Column<Guid>(type: "TEXT", nullable: true),
                    WorkPackageId = table.Column<Guid>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceArtifacts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SourceArtifacts_WorkPackages_WorkPackageId",
                        column: x => x.WorkPackageId,
                        principalTable: "WorkPackages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TaskEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadJson = table.Column<string>(type: "TEXT", nullable: true),
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    Type = table.Column<string>(type: "TEXT", nullable: false),
                    WorkPackageId = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TaskEvents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_TaskEvents_WorkPackages_WorkPackageId",
                        column: x => x.WorkPackageId,
                        principalTable: "WorkPackages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeChannels",
                columns: table => new
                {
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    ActiveReleaseId = table.Column<Guid>(type: "TEXT", nullable: true),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeChannels", x => x.Name);
                    table.ForeignKey(
                        name: "FK_KnowledgeChannels_KnowledgeReleases_ActiveReleaseId",
                        column: x => x.ActiveReleaseId,
                        principalTable: "KnowledgeReleases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeReleaseEntries",
                columns: table => new
                {
                    ReleaseId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EntryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EntryRevisionId = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeReleaseEntries", x => new { x.ReleaseId, x.EntryId });
                    table.ForeignKey(
                        name: "FK_KnowledgeReleaseEntries_KnowledgeEntries_EntryId",
                        column: x => x.EntryId,
                        principalTable: "KnowledgeEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_KnowledgeReleaseEntries_KnowledgeEntryRevisions_EntryRevisionId",
                        column: x => x.EntryRevisionId,
                        principalTable: "KnowledgeEntryRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_KnowledgeReleaseEntries_KnowledgeReleases_ReleaseId",
                        column: x => x.ReleaseId,
                        principalTable: "KnowledgeReleases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DraftRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    BaseManualHash = table.Column<string>(type: "TEXT", nullable: true),
                    BaseManualId = table.Column<int>(type: "INTEGER", nullable: true),
                    ChangeSetHash = table.Column<string>(type: "TEXT", nullable: false),
                    ChangesJson = table.Column<string>(type: "TEXT", nullable: false),
                    ContentHash = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedByRunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DocumentJson = table.Column<string>(type: "TEXT", nullable: false),
                    DraftId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DraftTreeBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    InputSnapshotHash = table.Column<string>(type: "TEXT", nullable: false),
                    IssuesJson = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeReleaseId = table.Column<Guid>(type: "TEXT", nullable: true),
                    MachineProfileJson = table.Column<string>(type: "TEXT", nullable: true),
                    RevisionNo = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceSetHash = table.Column<string>(type: "TEXT", nullable: false),
                    TranslationSnapshotHash = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DraftRevisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DraftRevisions_AutomationDrafts_DraftId",
                        column: x => x.DraftId,
                        principalTable: "AutomationDrafts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DraftRevisions_AutomationRuns_CreatedByRunId",
                        column: x => x.CreatedByRunId,
                        principalTable: "AutomationRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "StepExecutions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AttemptNo = table.Column<int>(type: "INTEGER", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ErrorCode = table.Column<string>(type: "TEXT", nullable: true),
                    ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                    FenceToken = table.Column<long>(type: "INTEGER", nullable: false),
                    InputHash = table.Column<string>(type: "TEXT", nullable: false),
                    OutputBlobHash = table.Column<string>(type: "TEXT", nullable: true),
                    OutputHash = table.Column<string>(type: "TEXT", nullable: true),
                    OutputJson = table.Column<string>(type: "TEXT", nullable: true),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    StepKey = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StepExecutions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_StepExecutions_AutomationRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "AutomationRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WorkflowCheckpoints",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AgentIdentityHash = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    FrameworkVersion = table.Column<string>(type: "TEXT", nullable: false),
                    ParentId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PayloadBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadHash = table.Column<string>(type: "TEXT", nullable: false),
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SchemaVersion = table.Column<string>(type: "TEXT", nullable: false),
                    Sequence = table.Column<int>(type: "INTEGER", nullable: false),
                    WorkflowVersion = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkflowCheckpoints", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WorkflowCheckpoints_AutomationRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "AutomationRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "SourceRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    BlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    ByteLength = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DeclaredAuthorityScopeJson = table.Column<string>(type: "TEXT", nullable: false),
                    MediaType = table.Column<string>(type: "TEXT", nullable: false),
                    ParserVersion = table.Column<string>(type: "TEXT", nullable: false),
                    PrivacyClass = table.Column<string>(type: "TEXT", nullable: false),
                    RevisionNo = table.Column<int>(type: "INTEGER", nullable: false),
                    SourceArtifactId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceRole = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceRevisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SourceRevisions_SourceArtifacts_SourceArtifactId",
                        column: x => x.SourceArtifactId,
                        principalTable: "SourceArtifacts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SourceRevisions_SourceBlobs_BlobHash",
                        column: x => x.BlobHash,
                        principalTable: "SourceBlobs",
                        principalColumn: "Hash",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ElementKnowledgeBindings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AppliedDescriptionHash = table.Column<string>(type: "TEXT", nullable: false),
                    BlockId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DraftRevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ElementId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EntryRevisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    KnowledgeReleaseId = table.Column<Guid>(type: "TEXT", nullable: false),
                    MatchKind = table.Column<string>(type: "TEXT", nullable: false),
                    NodeKey = table.Column<Guid>(type: "TEXT", nullable: false),
                    Origin = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewState = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ElementKnowledgeBindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ElementKnowledgeBindings_DraftRevisions_DraftRevisionId",
                        column: x => x.DraftRevisionId,
                        principalTable: "DraftRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ElementKnowledgeBindings_KnowledgeEntryRevisions_EntryRevisionId",
                        column: x => x.EntryRevisionId,
                        principalTable: "KnowledgeEntryRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ElementKnowledgeBindings_KnowledgeReleases_KnowledgeReleaseId",
                        column: x => x.KnowledgeReleaseId,
                        principalTable: "KnowledgeReleases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReviewPackages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ArtifactsJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DraftRevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    IssuesJson = table.Column<string>(type: "TEXT", nullable: false),
                    OperationsJson = table.Column<string>(type: "TEXT", nullable: false),
                    PackageHash = table.Column<string>(type: "TEXT", nullable: false),
                    PreparedArtifactManifestBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    PreparedArtifactManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    PublicationPlanBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    PublicationPlanHash = table.Column<string>(type: "TEXT", nullable: false),
                    QaManifestBlobHash = table.Column<string>(type: "TEXT", nullable: true),
                    QaManifestHash = table.Column<string>(type: "TEXT", nullable: true),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    ValidationReportHash = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewPackages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewPackages_DraftRevisions_DraftRevisionId",
                        column: x => x.DraftRevisionId,
                        principalTable: "DraftRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ToolInvocations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ArgumentsHash = table.Column<string>(type: "TEXT", nullable: false),
                    EndedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ExpectedVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", nullable: false),
                    MutationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ResultBlobHash = table.Column<string>(type: "TEXT", nullable: true),
                    ResultJson = table.Column<string>(type: "TEXT", nullable: true),
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    StepId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ToolName = table.Column<string>(type: "TEXT", nullable: false),
                    ToolVersion = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ToolInvocations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ToolInvocations_AutomationRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "AutomationRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ToolInvocations_StepExecutions_StepId",
                        column: x => x.StepId,
                        principalTable: "StepExecutions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "EvidenceItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AnalysisVersion = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Excerpt = table.Column<string>(type: "TEXT", nullable: true),
                    ExtractionMethod = table.Column<string>(type: "TEXT", nullable: false),
                    ExtractionVersion = table.Column<string>(type: "TEXT", nullable: false),
                    FactKind = table.Column<string>(type: "TEXT", nullable: false),
                    ImageOccurrenceId = table.Column<Guid>(type: "TEXT", nullable: true),
                    LocatorJson = table.Column<string>(type: "TEXT", nullable: true),
                    OcrBox = table.Column<string>(type: "TEXT", nullable: true),
                    RawTextHash = table.Column<string>(type: "TEXT", nullable: true),
                    SemanticRole = table.Column<string>(type: "TEXT", nullable: false),
                    SourceRevisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Unit = table.Column<string>(type: "TEXT", nullable: true),
                    ValueJson = table.Column<string>(type: "TEXT", nullable: true),
                    VerificationState = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EvidenceItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EvidenceItems_SourceRevisions_SourceRevisionId",
                        column: x => x.SourceRevisionId,
                        principalTable: "SourceRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeImportRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    CandidateCount = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    GroupCount = table.Column<int>(type: "INTEGER", nullable: false),
                    ParserVersion = table.Column<string>(type: "TEXT", nullable: false),
                    ReusedExisting = table.Column<bool>(type: "INTEGER", nullable: false),
                    SourceArtifactId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceHash = table.Column<string>(type: "TEXT", nullable: false),
                    SourceRevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    WarningsJson = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeImportRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KnowledgeImportRuns_SourceArtifacts_SourceArtifactId",
                        column: x => x.SourceArtifactId,
                        principalTable: "SourceArtifacts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_KnowledgeImportRuns_SourceRevisions_SourceRevisionId",
                        column: x => x.SourceRevisionId,
                        principalTable: "SourceRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ManualFinalApprovals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ActorDisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    ApprovedOperationIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DraftRevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PackageHash = table.Column<string>(type: "TEXT", nullable: false),
                    PreparedArtifactManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    PublicationPlanHash = table.Column<string>(type: "TEXT", nullable: false),
                    QaManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewPackageId = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ManualFinalApprovals", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ManualFinalApprovals_ReviewPackages_ReviewPackageId",
                        column: x => x.ReviewPackageId,
                        principalTable: "ReviewPackages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ReviewOperationDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Action = table.Column<string>(type: "TEXT", nullable: false),
                    ActorDisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    CarriedFromDecisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Comment = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EditedPayloadHash = table.Column<string>(type: "TEXT", nullable: true),
                    PackageHash = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SelectedOperationIdsJson = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewOperationDecisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReviewOperationDecisions_ReviewOperationDecisions_CarriedFromDecisionId",
                        column: x => x.CarriedFromDecisionId,
                        principalTable: "ReviewOperationDecisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReviewOperationDecisions_ReviewPackages_ReviewPackageId",
                        column: x => x.ReviewPackageId,
                        principalTable: "ReviewPackages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeCandidates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    CandidateVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    Classification = table.Column<string>(type: "TEXT", nullable: false),
                    ContextJson = table.Column<string>(type: "TEXT", nullable: false),
                    ContextKey = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: false),
                    DescriptionKey = table.Column<string>(type: "TEXT", nullable: false),
                    ElementKind = table.Column<string>(type: "TEXT", nullable: false),
                    Fingerprint = table.Column<string>(type: "TEXT", nullable: false),
                    GroupHeading = table.Column<string>(type: "TEXT", nullable: true),
                    GroupId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ImportRunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    LabelKey = table.Column<string>(type: "TEXT", nullable: false),
                    LocationsJson = table.Column<string>(type: "TEXT", nullable: false),
                    Origin = table.Column<string>(type: "TEXT", nullable: false),
                    PrimaryLocatorJson = table.Column<string>(type: "TEXT", nullable: false),
                    RawLabel = table.Column<string>(type: "TEXT", nullable: false),
                    RiskCodesJson = table.Column<string>(type: "TEXT", nullable: false),
                    ScreenTitle = table.Column<string>(type: "TEXT", nullable: true),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    TemplateProposalJson = table.Column<string>(type: "TEXT", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeCandidates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KnowledgeCandidates_KnowledgeCandidateGroups_GroupId",
                        column: x => x.GroupId,
                        principalTable: "KnowledgeCandidateGroups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_KnowledgeCandidates_KnowledgeImportRuns_ImportRunId",
                        column: x => x.ImportRunId,
                        principalTable: "KnowledgeImportRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ManualApprovalRevocations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    ApprovalId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ManualApprovalRevocations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ManualApprovalRevocations_ManualFinalApprovals_ApprovalId",
                        column: x => x.ApprovalId,
                        principalTable: "ManualFinalApprovals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PublicationAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ApprovedPackageHash = table.Column<string>(type: "TEXT", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    DbCommittedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ExpectedBaseHash = table.Column<string>(type: "TEXT", nullable: true),
                    FenceToken = table.Column<long>(type: "INTEGER", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", nullable: false),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    LeaseOwner = table.Column<string>(type: "TEXT", nullable: true),
                    ManualFinalApprovalId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ManualId = table.Column<int>(type: "INTEGER", nullable: true),
                    PreparedArtifactManifestBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    PreparedArtifactManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    PublicationPlanBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    PublicationPlanHash = table.Column<string>(type: "TEXT", nullable: false),
                    ReleaseVersion = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PublicationAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PublicationAttempts_ManualFinalApprovals_ManualFinalApprovalId",
                        column: x => x.ManualFinalApprovalId,
                        principalTable: "ManualFinalApprovals",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PublicationAttempts_ReviewPackages_ReviewPackageId",
                        column: x => x.ReviewPackageId,
                        principalTable: "ReviewPackages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "HumanVerifiedAssertions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    FactKind = table.Column<string>(type: "TEXT", nullable: false),
                    Justification = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewOperationDecisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ReviewPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ScopeJson = table.Column<string>(type: "TEXT", nullable: false),
                    SupportingEvidenceIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ValueJson = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HumanVerifiedAssertions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_HumanVerifiedAssertions_ReviewOperationDecisions_ReviewOperationDecisionId",
                        column: x => x.ReviewOperationDecisionId,
                        principalTable: "ReviewOperationDecisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_HumanVerifiedAssertions_ReviewPackages_ReviewPackageId",
                        column: x => x.ReviewPackageId,
                        principalTable: "ReviewPackages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeCandidateDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Action = table.Column<string>(type: "TEXT", nullable: false),
                    ActorDisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    ApprovedPayloadHash = table.Column<string>(type: "TEXT", nullable: true),
                    ApprovedValue = table.Column<string>(type: "TEXT", nullable: true),
                    CandidateGroupId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CandidateId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EvidenceManifestHash = table.Column<string>(type: "TEXT", nullable: true),
                    ExpectedCandidateVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    Origin = table.Column<string>(type: "TEXT", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", nullable: true),
                    ScopeJson = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeCandidateDecisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KnowledgeCandidateDecisions_KnowledgeCandidateGroups_CandidateGroupId",
                        column: x => x.CandidateGroupId,
                        principalTable: "KnowledgeCandidateGroups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_KnowledgeCandidateDecisions_KnowledgeCandidates_CandidateId",
                        column: x => x.CandidateId,
                        principalTable: "KnowledgeCandidates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PublicationArtifacts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ApprovedArtifactHash = table.Column<string>(type: "TEXT", nullable: false),
                    ArchiveBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    AttemptId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ExpectedExistingHash = table.Column<string>(type: "TEXT", nullable: true),
                    ExpectedExistingState = table.Column<string>(type: "TEXT", nullable: false),
                    FinalRelativePath = table.Column<string>(type: "TEXT", nullable: false),
                    Format = table.Column<string>(type: "TEXT", nullable: false),
                    Language = table.Column<string>(type: "TEXT", nullable: false),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    Length = table.Column<long>(type: "INTEGER", nullable: false),
                    StagedRelativePath = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PublicationArtifacts", x => x.Id);
                    table.CheckConstraint("CK_PublicationArtifact_ExpectedExisting", "(ExpectedExistingState = 'Absent' AND ExpectedExistingHash IS NULL) OR (ExpectedExistingState = 'Present' AND length(ExpectedExistingHash) = 64 AND ExpectedExistingHash NOT GLOB '*[^0-9a-f]*')");
                    table.ForeignKey(
                        name: "FK_PublicationArtifacts_PublicationAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "PublicationAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PublicationSnapshotLinks",
                columns: table => new
                {
                    AttemptId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ManualSnapshotId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PublicationSnapshotLinks", x => new { x.AttemptId, x.ManualSnapshotId });
                    table.ForeignKey(
                        name: "FK_PublicationSnapshotLinks_PublicationAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "PublicationAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PublicationSnapshotLinks_Snapshots_ManualSnapshotId",
                        column: x => x.ManualSnapshotId,
                        principalTable: "Snapshots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeEvidenceBindings",
                columns: table => new
                {
                    EntryRevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EvidenceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeCandidateDecisionId = table.Column<Guid>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeEvidenceBindings", x => new { x.EntryRevisionId, x.EvidenceId, x.Role });
                    table.ForeignKey(
                        name: "FK_KnowledgeEvidenceBindings_EvidenceItems_EvidenceId",
                        column: x => x.EvidenceId,
                        principalTable: "EvidenceItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_KnowledgeEvidenceBindings_KnowledgeCandidateDecisions_KnowledgeCandidateDecisionId",
                        column: x => x.KnowledgeCandidateDecisionId,
                        principalTable: "KnowledgeCandidateDecisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_KnowledgeEvidenceBindings_KnowledgeEntryRevisions_EntryRevisionId",
                        column: x => x.EntryRevisionId,
                        principalTable: "KnowledgeEntryRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AutomationDrafts_WorkPackageId",
                table: "AutomationDrafts",
                column: "WorkPackageId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AutomationRuns_WorkPackageId_Generation",
                table: "AutomationRuns",
                columns: new[] { "WorkPackageId", "Generation" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DraftRevisions_CreatedByRunId",
                table: "DraftRevisions",
                column: "CreatedByRunId");

            migrationBuilder.CreateIndex(
                name: "IX_DraftRevisions_DraftId_RevisionNo",
                table: "DraftRevisions",
                columns: new[] { "DraftId", "RevisionNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ElementKnowledgeBindings_DraftRevisionId_NodeKey",
                table: "ElementKnowledgeBindings",
                columns: new[] { "DraftRevisionId", "NodeKey" });

            migrationBuilder.CreateIndex(
                name: "IX_ElementKnowledgeBindings_DraftRevisionId_NodeKey_BlockId_ElementId",
                table: "ElementKnowledgeBindings",
                columns: new[] { "DraftRevisionId", "NodeKey", "BlockId", "ElementId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ElementKnowledgeBindings_EntryRevisionId",
                table: "ElementKnowledgeBindings",
                column: "EntryRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_ElementKnowledgeBindings_KnowledgeReleaseId",
                table: "ElementKnowledgeBindings",
                column: "KnowledgeReleaseId");

            migrationBuilder.CreateIndex(
                name: "IX_EvidenceItems_FactKind_SemanticRole",
                table: "EvidenceItems",
                columns: new[] { "FactKind", "SemanticRole" });

            migrationBuilder.CreateIndex(
                name: "IX_EvidenceItems_SourceRevisionId",
                table: "EvidenceItems",
                column: "SourceRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_HumanVerifiedAssertions_ReviewOperationDecisionId",
                table: "HumanVerifiedAssertions",
                column: "ReviewOperationDecisionId");

            migrationBuilder.CreateIndex(
                name: "IX_HumanVerifiedAssertions_ReviewPackageId",
                table: "HumanVerifiedAssertions",
                column: "ReviewPackageId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeApprovalRevocations_ApprovalId",
                table: "KnowledgeApprovalRevocations",
                column: "ApprovalId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeCandidateDecisions_CandidateGroupId",
                table: "KnowledgeCandidateDecisions",
                column: "CandidateGroupId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeCandidateDecisions_CandidateId",
                table: "KnowledgeCandidateDecisions",
                column: "CandidateId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeCandidateGroups_GroupKind_LabelKey",
                table: "KnowledgeCandidateGroups",
                columns: new[] { "GroupKind", "LabelKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeCandidates_Fingerprint",
                table: "KnowledgeCandidates",
                column: "Fingerprint",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeCandidates_GroupId_ContextKey",
                table: "KnowledgeCandidates",
                columns: new[] { "GroupId", "ContextKey" });

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeCandidates_ImportRunId",
                table: "KnowledgeCandidates",
                column: "ImportRunId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeCandidates_LabelKey_Status",
                table: "KnowledgeCandidates",
                columns: new[] { "LabelKey", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeChannels_ActiveReleaseId",
                table: "KnowledgeChannels",
                column: "ActiveReleaseId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeEntries_LegacyLabelEntryId",
                table: "KnowledgeEntries",
                column: "LegacyLabelEntryId",
                unique: true,
                filter: "LegacyLabelEntryId IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeEntries_LegacyPatternId",
                table: "KnowledgeEntries",
                column: "LegacyPatternId",
                unique: true,
                filter: "LegacyPatternId IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeEntryRevisions_EntryId_RevisionNo",
                table: "KnowledgeEntryRevisions",
                columns: new[] { "EntryId", "RevisionNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeEntryRevisions_LabelKey_ScopeOwnerKey",
                table: "KnowledgeEntryRevisions",
                columns: new[] { "LabelKey", "ScopeOwnerKey" });

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeEvidenceBindings_EvidenceId",
                table: "KnowledgeEvidenceBindings",
                column: "EvidenceId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeEvidenceBindings_KnowledgeCandidateDecisionId",
                table: "KnowledgeEvidenceBindings",
                column: "KnowledgeCandidateDecisionId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeImportRuns_SourceArtifactId_SourceHash_ParserVersion",
                table: "KnowledgeImportRuns",
                columns: new[] { "SourceArtifactId", "SourceHash", "ParserVersion" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeImportRuns_SourceRevisionId",
                table: "KnowledgeImportRuns",
                column: "SourceRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeReleaseApprovals_PreviewId",
                table: "KnowledgeReleaseApprovals",
                column: "PreviewId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeReleaseEntries_EntryId",
                table: "KnowledgeReleaseEntries",
                column: "EntryId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeReleaseEntries_EntryRevisionId",
                table: "KnowledgeReleaseEntries",
                column: "EntryRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeReleasePreviews_Status",
                table: "KnowledgeReleasePreviews",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeReleases_ApprovalId",
                table: "KnowledgeReleases",
                column: "ApprovalId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeReleases_ParentReleaseId",
                table: "KnowledgeReleases",
                column: "ParentReleaseId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeReleases_Version",
                table: "KnowledgeReleases",
                column: "Version",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ManualApprovalRevocations_ApprovalId",
                table: "ManualApprovalRevocations",
                column: "ApprovalId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ManualFinalApprovals_ReviewPackageId",
                table: "ManualFinalApprovals",
                column: "ReviewPackageId");

            migrationBuilder.CreateIndex(
                name: "IX_OutputRoots_AuthorizedPath",
                table: "OutputRoots",
                column: "AuthorizedPath",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PublicationArtifacts_AttemptId_Language_Format",
                table: "PublicationArtifacts",
                columns: new[] { "AttemptId", "Language", "Format" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PublicationAttempts_IdempotencyKey",
                table: "PublicationAttempts",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PublicationAttempts_ManualFinalApprovalId",
                table: "PublicationAttempts",
                column: "ManualFinalApprovalId");

            migrationBuilder.CreateIndex(
                name: "IX_PublicationAttempts_ReviewPackageId_Status",
                table: "PublicationAttempts",
                columns: new[] { "ReviewPackageId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PublicationSnapshotLinks_ManualSnapshotId",
                table: "PublicationSnapshotLinks",
                column: "ManualSnapshotId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewOperationDecisions_CarriedFromDecisionId",
                table: "ReviewOperationDecisions",
                column: "CarriedFromDecisionId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewOperationDecisions_ReviewPackageId",
                table: "ReviewOperationDecisions",
                column: "ReviewPackageId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewPackages_DraftRevisionId",
                table: "ReviewPackages",
                column: "DraftRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewPackages_PackageHash",
                table: "ReviewPackages",
                column: "PackageHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SourceArtifacts_WorkPackageId",
                table: "SourceArtifacts",
                column: "WorkPackageId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceRevisions_BlobHash",
                table: "SourceRevisions",
                column: "BlobHash");

            migrationBuilder.CreateIndex(
                name: "IX_SourceRevisions_SourceArtifactId_BlobHash",
                table: "SourceRevisions",
                columns: new[] { "SourceArtifactId", "BlobHash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SourceRevisions_SourceArtifactId_RevisionNo",
                table: "SourceRevisions",
                columns: new[] { "SourceArtifactId", "RevisionNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StepExecutions_RunId_StepKey_InputHash_AttemptNo",
                table: "StepExecutions",
                columns: new[] { "RunId", "StepKey", "InputHash", "AttemptNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TaskEvents_WorkPackageId_Sequence",
                table: "TaskEvents",
                columns: new[] { "WorkPackageId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ToolInvocations_IdempotencyKey",
                table: "ToolInvocations",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ToolInvocations_RunId_ToolName",
                table: "ToolInvocations",
                columns: new[] { "RunId", "ToolName" });

            migrationBuilder.CreateIndex(
                name: "IX_ToolInvocations_StepId",
                table: "ToolInvocations",
                column: "StepId");

            migrationBuilder.CreateIndex(
                name: "IX_TranslationJobs_ManualId_CreatedAtUtc",
                table: "TranslationJobs",
                columns: new[] { "ManualId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_TranslationJobs_Status",
                table: "TranslationJobs",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_Translations_Language",
                table: "Translations",
                column: "Language");

            migrationBuilder.CreateIndex(
                name: "IX_Translations_SourceHash_Language",
                table: "Translations",
                columns: new[] { "SourceHash", "Language" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowCheckpoints_RunId_Sequence",
                table: "WorkflowCheckpoints",
                columns: new[] { "RunId", "Sequence" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkPackages_OutputRootId",
                table: "WorkPackages",
                column: "OutputRootId");

            migrationBuilder.CreateIndex(
                name: "IX_WorkPackages_Status",
                table: "WorkPackages",
                column: "Status");
        }
    }
}
