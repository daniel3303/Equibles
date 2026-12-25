using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddReportedStatementKindVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "KindVersion",
                table: "ReportedFinancialStatement",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "IsLimitedScope",
                table: "ReportedFinancialStatement",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "TitleKind",
                table: "ReportedFinancialStatement",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TitleKind",
                table: "ReportedFinancialStatement");

            migrationBuilder.DropColumn(
                name: "IsLimitedScope",
                table: "ReportedFinancialStatement");

            migrationBuilder.DropColumn(
                name: "KindVersion",
                table: "ReportedFinancialStatement");
        }
    }
}
