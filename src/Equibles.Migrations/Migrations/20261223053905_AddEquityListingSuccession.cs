using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddEquityListingSuccession : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EquityListingSuccession",
                columns: table => new
                {
                    MarketIdentifierCode = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: false),
                    ReplacedIsin = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    Ticker = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EquityListingId = table.Column<Guid>(type: "uuid", nullable: false),
                    SuccessorIsin = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Evidence = table.Column<int>(type: "integer", nullable: false),
                    EvidenceSource = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    EffectiveOn = table.Column<DateOnly>(type: "date", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquityListingSuccession", x => new { x.MarketIdentifierCode, x.ReplacedIsin });
                    table.ForeignKey(
                        name: "FK_EquityListingSuccession_EquityListing_EquityListingId",
                        column: x => x.EquityListingId,
                        principalTable: "EquityListing",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EquityListingSuccession_EquityListingId",
                table: "EquityListingSuccession",
                column: "EquityListingId");

            migrationBuilder.CreateIndex(
                name: "IX_EquityListingSuccession_Ticker_MarketIdentifierCode",
                table: "EquityListingSuccession",
                columns: new[] { "Ticker", "MarketIdentifierCode" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EquityListingSuccession");
        }
    }
}
