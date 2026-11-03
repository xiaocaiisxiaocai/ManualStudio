using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ManualStudio.Data.Migrations
{
    /// <inheritdoc />
    public partial class KnowledgeReleases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "KnowledgeEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    LegacyLabelEntryId = table.Column<int>(type: "INTEGER", nullable: true),
                    LegacyPatternId = table.Column<int>(type: "INTEGER", nullable: true),
                    ArchivedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                    ExpectedActiveReleaseId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CandidateDecisionManifestBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    CandidateDecisionManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    ProposedReleaseManifestBlobHash = table.Column<string>(type: "TEXT", nullable: false),
                    ProposedReleaseManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    PreviewHash = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeReleasePreviews", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeEntryRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    EntryId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RevisionNo = table.Column<int>(type: "INTEGER", nullable: false),
                    RawLabel = table.Column<string>(type: "TEXT", nullable: false),
                    LabelKey = table.Column<string>(type: "TEXT", nullable: false),
                    AliasesJson = table.Column<string>(type: "TEXT", nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: false),
                    ElementKind = table.Column<string>(type: "TEXT", nullable: false),
                    Language = table.Column<string>(type: "TEXT", nullable: false),
                    ScopeOwnerKey = table.Column<string>(type: "TEXT", nullable: false),
                    ContextRuleJson = table.Column<string>(type: "TEXT", nullable: true),
                    ParametersJson = table.Column<string>(type: "TEXT", nullable: true),
                    Origin = table.Column<string>(type: "TEXT", nullable: false),
                    VerificationState = table.Column<string>(type: "TEXT", nullable: false),
                    ContentHash = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                    PreviewId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PreviewHash = table.Column<string>(type: "TEXT", nullable: false),
                    DecisionManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    ExpectedActiveReleaseId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    Origin = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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

            migrationBuilder.CreateTable(
                name: "KnowledgeApprovalRevocations",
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
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    ParentReleaseId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ManifestHash = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    ApprovalId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PublishedBy = table.Column<string>(type: "TEXT", nullable: true),
                    PublishedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RowVersion = table.Column<int>(type: "INTEGER", nullable: false)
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
                name: "ElementKnowledgeBindings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DraftRevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    NodeKey = table.Column<Guid>(type: "TEXT", nullable: false),
                    BlockId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ElementId = table.Column<Guid>(type: "TEXT", nullable: false),
                    KnowledgeReleaseId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EntryRevisionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    MatchKind = table.Column<string>(type: "TEXT", nullable: false),
                    AppliedDescriptionHash = table.Column<string>(type: "TEXT", nullable: false),
                    Origin = table.Column<string>(type: "TEXT", nullable: false),
                    ReviewState = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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

            migrationBuilder.CreateIndex(
                name: "IX_ElementKnowledgeBindings_DraftRevisionId_ElementId",
                table: "ElementKnowledgeBindings",
                columns: new[] { "DraftRevisionId", "ElementId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ElementKnowledgeBindings_DraftRevisionId_NodeKey",
                table: "ElementKnowledgeBindings",
                columns: new[] { "DraftRevisionId", "NodeKey" });

            migrationBuilder.CreateIndex(
                name: "IX_ElementKnowledgeBindings_EntryRevisionId",
                table: "ElementKnowledgeBindings",
                column: "EntryRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_ElementKnowledgeBindings_KnowledgeReleaseId",
                table: "ElementKnowledgeBindings",
                column: "KnowledgeReleaseId");

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeApprovalRevocations_ApprovalId",
                table: "KnowledgeApprovalRevocations",
                column: "ApprovalId",
                unique: true);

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

            foreach (var table in new[]
                     {
                         "KnowledgeEntryRevisions", "KnowledgeEvidenceBindings", "KnowledgeReleaseEntries",
                         "KnowledgeReleaseApprovals", "KnowledgeApprovalRevocations",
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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ElementKnowledgeBindings");

            migrationBuilder.DropTable(
                name: "KnowledgeApprovalRevocations");

            migrationBuilder.DropTable(
                name: "KnowledgeChannels");

            migrationBuilder.DropTable(
                name: "KnowledgeEvidenceBindings");

            migrationBuilder.DropTable(
                name: "KnowledgeReleaseEntries");

            migrationBuilder.DropTable(
                name: "KnowledgeEntryRevisions");

            migrationBuilder.DropTable(
                name: "KnowledgeReleases");

            migrationBuilder.DropTable(
                name: "KnowledgeEntries");

            migrationBuilder.DropTable(
                name: "KnowledgeReleaseApprovals");

            migrationBuilder.DropTable(
                name: "KnowledgeReleasePreviews");
        }
    }
}
