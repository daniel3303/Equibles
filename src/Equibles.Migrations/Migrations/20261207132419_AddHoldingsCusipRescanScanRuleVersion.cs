using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddHoldingsCusipRescanScanRuleVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ScanRuleVersion",
                table: "HoldingsCusipRescan",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Requests closed before this release keep their completion. One an older release still
            // running closes after this point stays at 0, and the scan takes it up again.
            migrationBuilder.Sql(
                """
                UPDATE "HoldingsCusipRescan" SET "ScanRuleVersion" = 1 WHERE "CompletedAt" IS NOT NULL;
                """
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ScanRuleVersion",
                table: "HoldingsCusipRescan");
        }
    }
}
