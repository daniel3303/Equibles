using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddEquiblesApiPriceSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EquiblesAccountConnection",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PendingDeviceCode = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    PendingUserCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PendingVerificationUri = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    PendingExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PendingIntervalSeconds = table.Column<int>(type: "integer", nullable: false),
                    AccessToken = table.Column<string>(type: "text", nullable: true),
                    AccessTokenExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RefreshToken = table.Column<string>(type: "text", nullable: true),
                    ConnectedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquiblesAccountConnection", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "EquiblesPriceSeries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityListingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ticker = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    HistoryFetchedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CorporateActionsCheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastSyncedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquiblesPriceSeries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EquiblesPriceSeries_EquityListing_EquityListingId",
                        column: x => x.EquityListingId,
                        principalTable: "EquityListing",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EquiblesPriceSeries_EquityListingId",
                table: "EquiblesPriceSeries",
                column: "EquityListingId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EquiblesAccountConnection");

            migrationBuilder.DropTable(
                name: "EquiblesPriceSeries");
        }
    }
}
