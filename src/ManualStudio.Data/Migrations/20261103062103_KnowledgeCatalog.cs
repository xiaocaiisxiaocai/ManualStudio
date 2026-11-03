using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ManualStudio.Data.Migrations
{
    /// <inheritdoc />
    public partial class KnowledgeCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "KnowledgeCandidateGroups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    GroupKind = table.Column<string>(type: "TEXT", nullable: false),
                    LabelKey = table.Column<string>(type: "TEXT", nullable: false),
                    Classification = table.Column<string>(type: "TEXT", nullable: false),
                    RiskCodesJson = table.Column<string>(type: "TEXT", nullable: false),
                    SuggestedTemplateJson = table.Column<string>(type: "TEXT", nullable: true),
                    GroupVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    HasBlockingConflict = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KnowledgeCandidateGroups", x => x.Id);
                    table.CheckConstraint("CK_KnowledgeCandidateGroup_LabelKey", "length(trim(LabelKey)) > 0");
                });

            migrationBuilder.CreateTable(
                name: "KnowledgeImportRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceArtifactId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceRevisionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceHash = table.Column<string>(type: "TEXT", nullable: false),
                    ParserVersion = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    CandidateCount = table.Column<int>(type: "INTEGER", nullable: false),
                    GroupCount = table.Column<int>(type: "INTEGER", nullable: false),
                    ReusedExisting = table.Column<bool>(type: "INTEGER", nullable: false),
                    WarningsJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                name: "KnowledgeCandidates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    GroupId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ImportRunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Fingerprint = table.Column<string>(type: "TEXT", nullable: false),
                    RawLabel = table.Column<string>(type: "TEXT", nullable: false),
                    LabelKey = table.Column<string>(type: "TEXT", nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: false),
                    DescriptionKey = table.Column<string>(type: "TEXT", nullable: false),
                    ContextKey = table.Column<string>(type: "TEXT", nullable: false),
                    ContextJson = table.Column<string>(type: "TEXT", nullable: false),
                    GroupHeading = table.Column<string>(type: "TEXT", nullable: true),
                    ScreenTitle = table.Column<string>(type: "TEXT", nullable: true),
                    Classification = table.Column<string>(type: "TEXT", nullable: false),
                    ElementKind = table.Column<string>(type: "TEXT", nullable: false),
                    Origin = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    CandidateVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    PrimaryLocatorJson = table.Column<string>(type: "TEXT", nullable: false),
                    LocationsJson = table.Column<string>(type: "TEXT", nullable: false),
                    RiskCodesJson = table.Column<string>(type: "TEXT", nullable: false),
                    TemplateProposalJson = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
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
                name: "KnowledgeCandidateDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    CandidateGroupId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CandidateId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ExpectedCandidateVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    Action = table.Column<string>(type: "TEXT", nullable: false),
                    ApprovedValue = table.Column<string>(type: "TEXT", nullable: true),
                    ApprovedPayloadHash = table.Column<string>(type: "TEXT", nullable: true),
                    ScopeJson = table.Column<string>(type: "TEXT", nullable: true),
                    Reason = table.Column<string>(type: "TEXT", nullable: true),
                    EvidenceManifestHash = table.Column<string>(type: "TEXT", nullable: true),
                    ActorIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    ActorDisplayName = table.Column<string>(type: "TEXT", nullable: false),
                    Origin = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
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
                name: "IX_KnowledgeImportRuns_SourceArtifactId_SourceHash_ParserVersion",
                table: "KnowledgeImportRuns",
                columns: new[] { "SourceArtifactId", "SourceHash", "ParserVersion" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_KnowledgeImportRuns_SourceRevisionId",
                table: "KnowledgeImportRuns",
                column: "SourceRevisionId");

            foreach (var table in new[] { "KnowledgeCandidateDecisions", "KnowledgeImportRuns" })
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
                name: "KnowledgeCandidateDecisions");

            migrationBuilder.DropTable(
                name: "KnowledgeCandidates");

            migrationBuilder.DropTable(
                name: "KnowledgeCandidateGroups");

            migrationBuilder.DropTable(
                name: "KnowledgeImportRuns");
        }
    }
}
