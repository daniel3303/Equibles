using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddUnusableAdjustedCloseIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_EquityDailyStockPrice_UnusableAdjustedClose",
                table: "EquityDailyStockPrice",
                columns: new[] { "EquityListingId", "Date" },
                filter: "\"AdjustedClose\" <= 0 AND \"Close\" > 0")
                .Annotation("Npgsql:CreatedConcurrently", true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EquityDailyStockPrice_UnusableAdjustedClose",
                table: "EquityDailyStockPrice");
        }
    }
}
