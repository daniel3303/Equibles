using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class InsiderHoldingAttributionAndFloatReason : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "FreeFloatUnavailableReason",
                table: "StockQuarterlyHolderSignals",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HoldingNotes",
                table: "InsiderFiling",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReportingOwners",
                table: "InsiderFiling",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FreeFloatUnavailableReason",
                table: "StockQuarterlyHolderSignals");

            migrationBuilder.DropColumn(
                name: "HoldingNotes",
                table: "InsiderFiling");

            migrationBuilder.DropColumn(
                name: "ReportingOwners",
                table: "InsiderFiling");
        }
    }
}
