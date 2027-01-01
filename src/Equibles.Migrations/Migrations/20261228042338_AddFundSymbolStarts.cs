using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFundSymbolStarts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EquityListingFundSymbolStart",
                columns: table => new
                {
                    EquityListingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ticker = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FirstTradedOn = table.Column<DateOnly>(type: "date", nullable: false),
                    StartsOn = table.Column<DateOnly>(type: "date", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OwedBefore = table.Column<DateOnly>(type: "date", nullable: true),
                    WithdrawnFrom = table.Column<DateOnly>(type: "date", nullable: true),
                    MovedRows = table.Column<int>(type: "integer", nullable: false),
                    WithdrawnRows = table.Column<int>(type: "integer", nullable: false),
                    IdenticalCollisions = table.Column<int>(type: "integer", nullable: false),
                    ConflictingCollisions = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquityListingFundSymbolStart", x => new { x.EquityListingId, x.Ticker });
                    table.ForeignKey(
                        name: "FK_EquityListingFundSymbolStart_EquityListing_EquityListingId",
                        column: x => x.EquityListingId,
                        principalTable: "EquityListing",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ShortInterestSettlement",
                columns: table => new
                {
                    SettlementDate = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShortInterestSettlement", x => x.SettlementDate);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EquityListingFundSymbolStart");

            migrationBuilder.DropTable(
                name: "ShortInterestSettlement");
        }
    }
}
