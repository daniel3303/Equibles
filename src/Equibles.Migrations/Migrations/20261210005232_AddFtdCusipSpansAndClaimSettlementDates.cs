using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFtdCusipSpansAndClaimSettlementDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "FirstSettledOn",
                table: "EquityListingCusipEvidence",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "LastSettledOn",
                table: "EquityListingCusipEvidence",
                type: "date",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "FailToDeliverCusipSpan",
                columns: table => new
                {
                    Cusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    Symbol = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FirstSettledOn = table.Column<DateOnly>(type: "date", nullable: false),
                    LastSettledOn = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FailToDeliverCusipSpan", x => new { x.Cusip, x.Symbol });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FailToDeliverCusipSpan");

            migrationBuilder.DropColumn(
                name: "FirstSettledOn",
                table: "EquityListingCusipEvidence");

            migrationBuilder.DropColumn(
                name: "LastSettledOn",
                table: "EquityListingCusipEvidence");
        }
    }
}
