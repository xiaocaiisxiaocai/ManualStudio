using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ManualStudio.Data.Migrations
{
    /// <inheritdoc />
    public partial class AutomationWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OutputRoots",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    AuthorizedPath = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                    RelativePath = table.Column<string>(type: "TEXT", nullable: false),
                    Length = table.Column<long>(type: "INTEGER", nullable: false),
                    MediaType = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceBlobs", x => x.Hash);
                });

            migrationBuilder.CreateTable(
                name: "WorkPackages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    CurrentStage = table.Column<string>(type: "TEXT", nullable: false),
                    CurrentRunId = table.Column<Guid>(type: "TEXT", nullable: true),
                    RunGeneration = table.Column<long>(type: "INTEGER", nullable: false),
                    TargetMachineId = table.Column<int>(type: "INTEGER", nullable: false),
                    TargetSpecJson = table.Column<string>(type: "TEXT", nullable: false),
                    LanguagesJson = table.Column<string>(type: "TEXT", nullable: false),
                    TemplateId = table.Column<int>(type: "INTEGER", nullable: true),
                    OutputRootId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DataPolicyJson = table.Column<string>(type: "TEXT", nullable: false),
                    SourceSetHash = table.Column<string>(type: "TEXT", nullable: false),
                    CurrentDraftRevisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    LastErrorCode = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false)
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
                name: "AutomationDrafts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CurrentRevisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false)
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
                    WorkPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Generation = table.Column<long>(type: "INTEGER", nullable: false),
                    WorkflowDefinitionVersion = table.Column<string>(type: "TEXT", nullable: false),
                    PolicyVersion = table.Column<string>(type: "TEXT", nullable: false),
                    ProviderProfileId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    FenceToken = table.Column<long>(type: "INTEGER", nullable: false),
                    LeaseOwner = table.Column<string>(type: "TEXT", nullable: true),
                    LeaseExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CancelRequestedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    BudgetJson = table.Column<string>(type: "TEXT", nullable: false),
                    UsageJson = table.Column<string>(type: "TEXT", nullable: false),
                    CheckpointHeadId = table.Column<string>(type: "TEXT", nullable: true),
                    CheckpointHeadHash = table.Column<string>(type: "TEXT", nullable: true),
                    StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false)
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
                    WorkPackageId = table.Column<Guid>(type: "TEXT", nullable: true),
                    LibrarySourceId = table.Column<Guid>(type: "TEXT", nullable: true),
                    DisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    CurrentRevisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ArchivedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                    WorkPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Sequence = table.Column<long>(type: "INTEGER", nullable: false),
                    Type = table.Column<string>(type: "TEXT", nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadJson = table.Column<string>(type: "TEXT", nullable: true),
                    AtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                name: "DraftRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DraftId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RevisionNo = table.Column<int>(type: "INTEGER", nullable: false),
                    BaseManualId = table.Column<int>(type: "INTEGER", nullable: true),
                    BaseManualHash = table.Column<string>(type: "TEXT", nullable: true),
                    InputSnapshotHash = table.Column<string>(type: "TEXT", nullable: false),
                    SourceSetHash = table.Column<string>(type: "TEXT", nullable: false),
                    KnowledgeReleaseId = table.Column<Guid>(type: "TEXT", nullable: true),
                    MachineProfileJson = table.Column<string>(type: "TEXT", nullable: true),
                    DraftTreeBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    TranslationSnapshotHash = table.Column<string>(type: "TEXT", nullable: true),
                    ChangeSetHash = table.Column<string>(type: "TEXT", nullable: false),
                    ContentHash = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedByRunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DocumentJson = table.Column<string>(type: "TEXT", nullable: false),
                    ChangesJson = table.Column<string>(type: "TEXT", nullable: false),
                    IssuesJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StepKey = table.Column<string>(type: "TEXT", nullable: false),
                    InputHash = table.Column<string>(type: "TEXT", nullable: false),
                    AttemptNo = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    FenceToken = table.Column<long>(type: "INTEGER", nullable: false),
                    OutputBlobHash = table.Column<string>(type: "TEXT", nullable: true),
                    OutputHash = table.Column<string>(type: "TEXT", nullable: true),
                    OutputJson = table.Column<string>(type: "TEXT", nullable: true),
                    ErrorCode = table.Column<string>(type: "TEXT", nullable: true),
                    ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                    StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false)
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
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Sequence = table.Column<int>(type: "INTEGER", nullable: false),
                    ParentId = table.Column<Guid>(type: "TEXT", nullable: true),
                    WorkflowVersion = table.Column<string>(type: "TEXT", nullable: false),
                    FrameworkVersion = table.Column<string>(type: "TEXT", nullable: false),
                    AgentIdentityHash = table.Column<string>(type: "TEXT", nullable: false),
                    SchemaVersion = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadHash = table.Column<string>(type: "TEXT", nullable: false),
                    PayloadBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                    SourceArtifactId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RevisionNo = table.Column<int>(type: "INTEGER", nullable: false),
                    BlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    ByteLength = table.Column<long>(type: "INTEGER", nullable: false),
                    MediaType = table.Column<string>(type: "TEXT", nullable: false),
                    SourceRole = table.Column<string>(type: "TEXT", nullable: false),
                    ParserVersion = table.Column<string>(type: "TEXT", nullable: false),
                    PrivacyClass = table.Column<string>(type: "TEXT", nullable: false),
                    DeclaredAuthorityScopeJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                name: "ReviewPackages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DraftRevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PackageHash = table.Column<string>(type: "TEXT", nullable: false),
                    ValidationReportHash = table.Column<string>(type: "TEXT", nullable: false),
                    PreparedArtifactManifestBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    PreparedArtifactManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    PublicationPlanBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    PublicationPlanHash = table.Column<string>(type: "TEXT", nullable: false),
                    QaManifestBlobHash = table.Column<string>(type: "TEXT", nullable: true),
                    QaManifestHash = table.Column<string>(type: "TEXT", nullable: true),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    OperationsJson = table.Column<string>(type: "TEXT", nullable: false),
                    IssuesJson = table.Column<string>(type: "TEXT", nullable: false),
                    ArtifactsJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false)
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
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StepId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ToolName = table.Column<string>(type: "TEXT", nullable: false),
                    ToolVersion = table.Column<string>(type: "TEXT", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "TEXT", nullable: false),
                    ArgumentsHash = table.Column<string>(type: "TEXT", nullable: false),
                    ExpectedVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    ResultBlobHash = table.Column<string>(type: "TEXT", nullable: true),
                    ResultJson = table.Column<string>(type: "TEXT", nullable: true),
                    MutationId = table.Column<Guid>(type: "TEXT", nullable: true),
                    StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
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
                    SourceRevisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    AnalysisVersion = table.Column<string>(type: "TEXT", nullable: false),
                    LocatorJson = table.Column<string>(type: "TEXT", nullable: true),
                    RawTextHash = table.Column<string>(type: "TEXT", nullable: true),
                    Excerpt = table.Column<string>(type: "TEXT", nullable: true),
                    ImageOccurrenceId = table.Column<Guid>(type: "TEXT", nullable: true),
                    OcrBox = table.Column<string>(type: "TEXT", nullable: true),
                    ExtractionMethod = table.Column<string>(type: "TEXT", nullable: false),
                    ExtractionVersion = table.Column<string>(type: "TEXT", nullable: false),
                    FactKind = table.Column<string>(type: "TEXT", nullable: false),
                    ValueJson = table.Column<string>(type: "TEXT", nullable: true),
                    Unit = table.Column<string>(type: "TEXT", nullable: true),
                    SemanticRole = table.Column<string>(type: "TEXT", nullable: false),
                    VerificationState = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                name: "ManualFinalApprovals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ReviewPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PackageHash = table.Column<string>(type: "TEXT", nullable: false),
                    DraftRevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ApprovedOperationIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    PreparedArtifactManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    PublicationPlanHash = table.Column<string>(type: "TEXT", nullable: false),
                    QaManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    ActorDisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                    ReviewPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PackageHash = table.Column<string>(type: "TEXT", nullable: false),
                    Action = table.Column<string>(type: "TEXT", nullable: false),
                    SelectedOperationIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    EditedPayloadHash = table.Column<string>(type: "TEXT", nullable: true),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    ActorDisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    Comment = table.Column<string>(type: "TEXT", nullable: true),
                    CarriedFromDecisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                name: "ManualApprovalRevocations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ApprovalId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                    IdempotencyKey = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ManualFinalApprovalId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ApprovedPackageHash = table.Column<string>(type: "TEXT", nullable: false),
                    PreparedArtifactManifestBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    PreparedArtifactManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    PublicationPlanBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    PublicationPlanHash = table.Column<string>(type: "TEXT", nullable: false),
                    ManualId = table.Column<int>(type: "INTEGER", nullable: true),
                    ReleaseVersion = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    ExpectedBaseHash = table.Column<string>(type: "TEXT", nullable: true),
                    LeaseOwner = table.Column<string>(type: "TEXT", nullable: true),
                    FenceToken = table.Column<long>(type: "INTEGER", nullable: false),
                    DbCommittedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false)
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
                    ReviewOperationDecisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ReviewPackageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    FactKind = table.Column<string>(type: "TEXT", nullable: false),
                    ValueJson = table.Column<string>(type: "TEXT", nullable: false),
                    ScopeJson = table.Column<string>(type: "TEXT", nullable: false),
                    Justification = table.Column<string>(type: "TEXT", nullable: false),
                    SupportingEvidenceIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                name: "PublicationArtifacts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AttemptId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Language = table.Column<string>(type: "TEXT", nullable: false),
                    Format = table.Column<string>(type: "TEXT", nullable: false),
                    StagedRelativePath = table.Column<string>(type: "TEXT", nullable: false),
                    ArchiveBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    FinalRelativePath = table.Column<string>(type: "TEXT", nullable: false),
                    ApprovedArtifactHash = table.Column<string>(type: "TEXT", nullable: false),
                    ExpectedExistingState = table.Column<string>(type: "TEXT", nullable: false),
                    ExpectedExistingHash = table.Column<string>(type: "TEXT", nullable: true),
                    Length = table.Column<long>(type: "INTEGER", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    LastError = table.Column<string>(type: "TEXT", nullable: true)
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

            // Append-only business records. The database, not only the repository, refuses in-place edits.
            foreach (var table in new[]
                     {
                         "SourceRevisions", "EvidenceItems", "DraftRevisions", "ReviewOperationDecisions",
                         "ManualFinalApprovals", "ManualApprovalRevocations", "HumanVerifiedAssertions",
                     })
            {
                migrationBuilder.Sql($"""
                    CREATE TRIGGER "TR_{table}_ImmutableUpdate" BEFORE UPDATE ON "{table}"
                    BEGIN SELECT RAISE(ABORT, '{table} is append-only'); END;
                    """);
                migrationBuilder.Sql($"""
                    CREATE TRIGGER "TR_{table}_ImmutableDelete" BEFORE DELETE ON "{table}"
                    BEGIN SELECT RAISE(ABORT, '{table} is append-only'); END;
                    """);
            }

            migrationBuilder.Sql("""
                CREATE TRIGGER "TR_SourceBlobs_ImmutableUpdate" BEFORE UPDATE ON "SourceBlobs"
                BEGIN SELECT RAISE(ABORT, 'SourceBlobs is content-addressed and append-only'); END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EvidenceItems");

            migrationBuilder.DropTable(
                name: "HumanVerifiedAssertions");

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
                name: "WorkflowCheckpoints");

            migrationBuilder.DropTable(
                name: "SourceRevisions");

            migrationBuilder.DropTable(
                name: "ReviewOperationDecisions");

            migrationBuilder.DropTable(
                name: "PublicationAttempts");

            migrationBuilder.DropTable(
                name: "StepExecutions");

            migrationBuilder.DropTable(
                name: "SourceArtifacts");

            migrationBuilder.DropTable(
                name: "SourceBlobs");

            migrationBuilder.DropTable(
                name: "ManualFinalApprovals");

            migrationBuilder.DropTable(
                name: "ReviewPackages");

            migrationBuilder.DropTable(
                name: "DraftRevisions");

            migrationBuilder.DropTable(
                name: "AutomationDrafts");

            migrationBuilder.DropTable(
                name: "AutomationRuns");

            migrationBuilder.DropTable(
                name: "WorkPackages");

            migrationBuilder.DropTable(
                name: "OutputRoots");
        }
    }
}
