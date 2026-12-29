using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFiscalYearNamingSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "FilingFiscalYearLabelOffset",
                table: "EquityIssuer",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FilingMajorityFiscalYearLabelOffset",
                table: "EquityIssuer",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FiscalYearLabelOffsetSource",
                table: "EquityIssuer",
                type: "integer",
                nullable: true);

            // Every naming stored so far came from the annual reports, so it is also what they say.
            migrationBuilder.Sql(
                """
                UPDATE "EquityIssuer" SET "FilingFiscalYearLabelOffset" = "FiscalYearLabelOffset"
                WHERE "FiscalYearLabelOffset" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FilingFiscalYearLabelOffset",
                table: "EquityIssuer");

            migrationBuilder.DropColumn(
                name: "FilingMajorityFiscalYearLabelOffset",
                table: "EquityIssuer");

            migrationBuilder.DropColumn(
                name: "FiscalYearLabelOffsetSource",
                table: "EquityIssuer");
        }
    }
}
