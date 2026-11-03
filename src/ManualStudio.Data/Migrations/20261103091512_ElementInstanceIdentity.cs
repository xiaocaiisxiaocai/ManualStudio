using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ManualStudio.Data.Migrations
{
    /// <inheritdoc />
    public partial class ElementInstanceIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ElementKnowledgeBindings_DraftRevisionId_ElementId",
                table: "ElementKnowledgeBindings");

            migrationBuilder.CreateIndex(
                name: "IX_ElementKnowledgeBindings_DraftRevisionId_NodeKey_BlockId_ElementId",
                table: "ElementKnowledgeBindings",
                columns: new[] { "DraftRevisionId", "NodeKey", "BlockId", "ElementId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ElementKnowledgeBindings_DraftRevisionId_NodeKey_BlockId_ElementId",
                table: "ElementKnowledgeBindings");

            migrationBuilder.CreateIndex(
                name: "IX_ElementKnowledgeBindings_DraftRevisionId_ElementId",
                table: "ElementKnowledgeBindings",
                columns: new[] { "DraftRevisionId", "ElementId" },
                unique: true);
        }
    }
}
