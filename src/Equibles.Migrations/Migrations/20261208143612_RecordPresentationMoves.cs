using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class RecordPresentationMoves : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EquityPresentationMove",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    FromListingId = table.Column<Guid>(type: "uuid", nullable: false),
                    ToListingId = table.Column<Guid>(type: "uuid", nullable: false),
                    MovedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    WithheldSharesOutstanding = table.Column<long>(type: "bigint", nullable: true),
                    WithheldMarketCapitalization = table.Column<double>(type: "double precision", nullable: true),
                    SettledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquityPresentationMove", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EquityPresentationMove_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EquityPresentationMove_EquityIssuerId",
                table: "EquityPresentationMove",
                column: "EquityIssuerId");

            migrationBuilder.CreateIndex(
                name: "IX_EquityPresentationMove_FromListingId",
                table: "EquityPresentationMove",
                column: "FromListingId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EquityPresentationMove");
        }
    }
}
