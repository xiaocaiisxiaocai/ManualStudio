using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ManualStudio.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddForeignKeysAndIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Legacy databases operated before PRAGMA foreign_keys = ON and explicit FK constraints.
            // Sanitize dangling optional references (preserving Scope invariants) and remove impossible orphan child rows
            // so enabling foreign_keys and rebuilding tables never leaves hidden FK violations or invisible ghost rows.
            migrationBuilder.Sql("""
                UPDATE Machines SET SeriesId = NULL WHERE SeriesId IS NOT NULL AND SeriesId NOT IN (SELECT Id FROM Series);
                UPDATE Machines SET BaseMachineId = NULL WHERE BaseMachineId IS NOT NULL AND (BaseMachineId = Id OR BaseMachineId NOT IN (SELECT Id FROM Machines));

                UPDATE Modules SET SeriesId = NULL, Scope = CASE WHEN Scope = 'Series' THEN 'Builtin' ELSE Scope END
                    WHERE SeriesId IS NOT NULL AND SeriesId NOT IN (SELECT Id FROM Series);
                UPDATE Modules SET MachineId = NULL, Scope = CASE WHEN Scope = 'Machine' THEN 'Builtin' ELSE Scope END
                    WHERE MachineId IS NOT NULL AND MachineId NOT IN (SELECT Id FROM Machines);
                UPDATE Modules SET BaseModuleId = NULL, BaseVersion = NULL
                    WHERE BaseModuleId IS NOT NULL AND (BaseModuleId = Id OR BaseModuleId NOT IN (SELECT Id FROM Modules));

                UPDATE Templates SET SeriesId = NULL WHERE SeriesId IS NOT NULL AND SeriesId NOT IN (SELECT Id FROM Series);
                UPDATE Manuals SET TemplateId = NULL WHERE TemplateId IS NOT NULL AND TemplateId NOT IN (SELECT Id FROM Templates);

                UPDATE LabelEntries SET SeriesId = NULL, Scope = CASE WHEN Scope = 'Series' THEN 'Builtin' ELSE Scope END
                    WHERE SeriesId IS NOT NULL AND SeriesId NOT IN (SELECT Id FROM Series);
                UPDATE LabelEntries SET MachineId = NULL, Scope = CASE WHEN Scope = 'Machine' THEN 'Builtin' ELSE Scope END
                    WHERE MachineId IS NOT NULL AND MachineId NOT IN (SELECT Id FROM Machines);

                DELETE FROM MachineDocuments WHERE MachineId NOT IN (SELECT Id FROM Machines);
                DELETE FROM Snapshots WHERE ManualId NOT IN (SELECT Id FROM Manuals);
                DELETE FROM ManualNodes WHERE ManualId NOT IN (SELECT Id FROM Manuals);
                DELETE FROM Manuals WHERE MachineId NOT IN (SELECT Id FROM Machines);
                DELETE FROM ModuleRevisions WHERE ModuleId NOT IN (SELECT Id FROM Modules);

                UPDATE ManualNodes SET ParentId = NULL WHERE ParentId IS NOT NULL AND (ParentId = Id OR ParentId NOT IN (SELECT Id FROM ManualNodes));
                UPDATE ManualNodes SET ModuleId = NULL WHERE ModuleId IS NOT NULL AND ModuleId NOT IN (SELECT Id FROM Modules);
                """);

            migrationBuilder.DropIndex(
                name: "IX_Snapshots_ManualId",
                table: "Snapshots");

            migrationBuilder.DropIndex(
                name: "IX_ManualNodes_ManualId",
                table: "ManualNodes");

            migrationBuilder.CreateIndex(
                name: "IX_Templates_SeriesId",
                table: "Templates",
                column: "SeriesId");

            migrationBuilder.CreateIndex(
                name: "IX_Snapshots_ManualId_CreatedAt",
                table: "Snapshots",
                columns: new[] { "ManualId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_Modules_BaseModuleId",
                table: "Modules",
                column: "BaseModuleId");

            migrationBuilder.CreateIndex(
                name: "IX_Modules_MachineId",
                table: "Modules",
                column: "MachineId");

            migrationBuilder.CreateIndex(
                name: "IX_Modules_Scope_MachineId",
                table: "Modules",
                columns: new[] { "Scope", "MachineId" });

            migrationBuilder.CreateIndex(
                name: "IX_Modules_SeriesId",
                table: "Modules",
                column: "SeriesId");

            migrationBuilder.CreateIndex(
                name: "IX_Manuals_TemplateId",
                table: "Manuals",
                column: "TemplateId");

            migrationBuilder.CreateIndex(
                name: "IX_ManualNodes_ManualId_ParentId_SortOrder",
                table: "ManualNodes",
                columns: new[] { "ManualId", "ParentId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_LabelEntries_MachineId",
                table: "LabelEntries",
                column: "MachineId");

            migrationBuilder.CreateIndex(
                name: "IX_LabelEntries_Scope_MachineId",
                table: "LabelEntries",
                columns: new[] { "Scope", "MachineId" });

            migrationBuilder.CreateIndex(
                name: "IX_LabelEntries_SeriesId",
                table: "LabelEntries",
                column: "SeriesId");

            migrationBuilder.AddForeignKey(
                name: "FK_LabelEntries_Machines_MachineId",
                table: "LabelEntries",
                column: "MachineId",
                principalTable: "Machines",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_LabelEntries_Series_SeriesId",
                table: "LabelEntries",
                column: "SeriesId",
                principalTable: "Series",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_ManualNodes_Modules_ModuleId",
                table: "ManualNodes",
                column: "ModuleId",
                principalTable: "Modules",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Manuals_Templates_TemplateId",
                table: "Manuals",
                column: "TemplateId",
                principalTable: "Templates",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Modules_Machines_MachineId",
                table: "Modules",
                column: "MachineId",
                principalTable: "Machines",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Modules_Modules_BaseModuleId",
                table: "Modules",
                column: "BaseModuleId",
                principalTable: "Modules",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Modules_Series_SeriesId",
                table: "Modules",
                column: "SeriesId",
                principalTable: "Series",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Templates_Series_SeriesId",
                table: "Templates",
                column: "SeriesId",
                principalTable: "Series",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_LabelEntries_Machines_MachineId",
                table: "LabelEntries");

            migrationBuilder.DropForeignKey(
                name: "FK_LabelEntries_Series_SeriesId",
                table: "LabelEntries");

            migrationBuilder.DropForeignKey(
                name: "FK_ManualNodes_Modules_ModuleId",
                table: "ManualNodes");

            migrationBuilder.DropForeignKey(
                name: "FK_Manuals_Templates_TemplateId",
                table: "Manuals");

            migrationBuilder.DropForeignKey(
                name: "FK_Modules_Machines_MachineId",
                table: "Modules");

            migrationBuilder.DropForeignKey(
                name: "FK_Modules_Modules_BaseModuleId",
                table: "Modules");

            migrationBuilder.DropForeignKey(
                name: "FK_Modules_Series_SeriesId",
                table: "Modules");

            migrationBuilder.DropForeignKey(
                name: "FK_Templates_Series_SeriesId",
                table: "Templates");

            migrationBuilder.DropIndex(
                name: "IX_Templates_SeriesId",
                table: "Templates");

            migrationBuilder.DropIndex(
                name: "IX_Snapshots_ManualId_CreatedAt",
                table: "Snapshots");

            migrationBuilder.DropIndex(
                name: "IX_Modules_BaseModuleId",
                table: "Modules");

            migrationBuilder.DropIndex(
                name: "IX_Modules_MachineId",
                table: "Modules");

            migrationBuilder.DropIndex(
                name: "IX_Modules_Scope_MachineId",
                table: "Modules");

            migrationBuilder.DropIndex(
                name: "IX_Modules_SeriesId",
                table: "Modules");

            migrationBuilder.DropIndex(
                name: "IX_Manuals_TemplateId",
                table: "Manuals");

            migrationBuilder.DropIndex(
                name: "IX_ManualNodes_ManualId_ParentId_SortOrder",
                table: "ManualNodes");

            migrationBuilder.DropIndex(
                name: "IX_LabelEntries_MachineId",
                table: "LabelEntries");

            migrationBuilder.DropIndex(
                name: "IX_LabelEntries_Scope_MachineId",
                table: "LabelEntries");

            migrationBuilder.DropIndex(
                name: "IX_LabelEntries_SeriesId",
                table: "LabelEntries");

            migrationBuilder.CreateIndex(
                name: "IX_Snapshots_ManualId",
                table: "Snapshots",
                column: "ManualId");

            migrationBuilder.CreateIndex(
                name: "IX_ManualNodes_ManualId",
                table: "ManualNodes",
                column: "ManualId");
        }
    }
}
