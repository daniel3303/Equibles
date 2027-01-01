using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddStockQuarterlyRankingActivity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "RankedAt",
                table: "AumQuarterlySnapshot",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "StockQuarterlyRankingActivity",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityListingId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProductTicker = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ReportDate = table.Column<DateOnly>(type: "date", nullable: false),
                    IsCombined = table.Column<bool>(type: "boolean", nullable: false),
                    PreviousReportDate = table.Column<DateOnly>(type: "date", nullable: true),
                    CurrentShares = table.Column<long>(type: "bigint", nullable: false),
                    PreviousShares = table.Column<long>(type: "bigint", nullable: false),
                    CurrentValue = table.Column<long>(type: "bigint", nullable: false),
                    PreviousValue = table.Column<long>(type: "bigint", nullable: false),
                    UnmatchedCurrentShares = table.Column<long>(type: "bigint", nullable: false),
                    UnmatchedPreviousShares = table.Column<long>(type: "bigint", nullable: false),
                    UnmatchedCurrentValue = table.Column<long>(type: "bigint", nullable: false),
                    UnmatchedPreviousValue = table.Column<long>(type: "bigint", nullable: false),
                    CurrentFilerCount = table.Column<int>(type: "integer", nullable: false),
                    PreviousFilerCount = table.Column<int>(type: "integer", nullable: false),
                    NewFilerCount = table.Column<int>(type: "integer", nullable: false),
                    SoldOutFilerCount = table.Column<int>(type: "integer", nullable: false),
                    ComputedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockQuarterlyRankingActivity", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StockQuarterlyRankingActivity_EquityIssuerId_ReportDate_IsC~",
                table: "StockQuarterlyRankingActivity",
                columns: new[] { "EquityIssuerId", "ReportDate", "IsCombined", "EquityListingId" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_StockQuarterlyRankingActivity_ReportDate_IsCombined",
                table: "StockQuarterlyRankingActivity",
                columns: new[] { "ReportDate", "IsCombined" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StockQuarterlyRankingActivity");

            migrationBuilder.DropColumn(
                name: "RankedAt",
                table: "AumQuarterlySnapshot");
        }
    }
}
