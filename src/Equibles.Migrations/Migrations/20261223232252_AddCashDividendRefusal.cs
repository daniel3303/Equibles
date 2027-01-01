using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddCashDividendRefusal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "SecondSourceAmountPerShare",
                table: "CashDividend",
                type: "numeric",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CashDividendRefusal",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityListingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    ExDate = table.Column<DateOnly>(type: "date", nullable: false),
                    AmountPerShare = table.Column<decimal>(type: "numeric", nullable: false),
                    RecordDate = table.Column<DateOnly>(type: "date", nullable: true),
                    PaymentDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Kinds = table.Column<int>(type: "integer", nullable: false),
                    ReturnOfCapitalPerShare = table.Column<decimal>(type: "numeric", nullable: true),
                    Reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PreviousClose = table.Column<decimal>(type: "numeric", nullable: false),
                    PreviousCloseDate = table.Column<DateOnly>(type: "date", nullable: false),
                    CreationTime = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CashDividendRefusal", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CashDividendRefusal_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CashDividendRefusal_EquityListing_EquityListingId",
                        column: x => x.EquityListingId,
                        principalTable: "EquityListing",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CashDividendRefusal_EquityIssuerId",
                table: "CashDividendRefusal",
                column: "EquityIssuerId");

            migrationBuilder.CreateIndex(
                name: "IX_CashDividendRefusal_EquityListingId_ExDate_Source",
                table: "CashDividendRefusal",
                columns: new[] { "EquityListingId", "ExDate", "Source" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CashDividendRefusal");

            migrationBuilder.DropColumn(
                name: "SecondSourceAmountPerShare",
                table: "CashDividend");
        }
    }
}
