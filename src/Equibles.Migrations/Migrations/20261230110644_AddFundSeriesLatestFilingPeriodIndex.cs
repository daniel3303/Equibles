using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFundSeriesLatestFilingPeriodIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_FundSeries_LatestFilingPeriod",
                table: "FundSeries",
                columns: new[] { "LatestNportFilingId", "LatestReportPeriodDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FundSeries_LatestFilingPeriod",
                table: "FundSeries");
        }
    }
}
