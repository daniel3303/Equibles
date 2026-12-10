using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class StoreStock13FQuarterSummaries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Stock13FQuarterSummary",
                columns: table => new
                {
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReportDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PositionRevision = table.Column<long>(type: "bigint", nullable: false),
                    TruncateRevision = table.Column<long>(type: "bigint", nullable: false),
                    Holders = table.Column<Guid[]>(type: "uuid[]", nullable: true),
                    ListedTickers = table.Column<string[]>(type: "text[]", nullable: true),
                    Shares = table.Column<long[]>(type: "bigint[]", nullable: true),
                    Values = table.Column<long[]>(type: "bigint[]", nullable: true),
                    Unvalued = table.Column<bool[]>(type: "boolean[]", nullable: true),
                    FilingDates = table.Column<DateOnly[]>(type: "date[]", nullable: true),
                    Accessions = table.Column<string[]>(type: "text[]", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Stock13FQuarterSummary", x => new { x.EquityIssuerId, x.ReportDate });
                });

            migrationBuilder.CreateIndex(
                name: "IX_Stock13FQuarterSummary_ReportDate",
                table: "Stock13FQuarterSummary",
                column: "ReportDate");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Stock13FQuarterSummary");
        }
    }
}
