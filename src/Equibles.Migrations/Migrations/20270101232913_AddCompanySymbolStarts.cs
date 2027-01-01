using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddCompanySymbolStarts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CompanySymbolCheck",
                columns: table => new
                {
                    CheckedOn = table.Column<DateOnly>(type: "date", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Listings = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CompanySymbolCheck", x => x.CheckedOn);
                });

            migrationBuilder.CreateTable(
                name: "EquityListingCompanySymbolRows",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityListingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ticker = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Dataset = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ClosedEquityListingId = table.Column<Guid>(type: "uuid", nullable: true),
                    FirstOn = table.Column<DateOnly>(type: "date", nullable: false),
                    LastOn = table.Column<DateOnly>(type: "date", nullable: false),
                    RowCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquityListingCompanySymbolRows", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EquityListingCompanySymbolRows_EquityListing_ClosedEquityLi~",
                        column: x => x.ClosedEquityListingId,
                        principalTable: "EquityListing",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_EquityListingCompanySymbolRows_EquityListing_EquityListingId",
                        column: x => x.EquityListingId,
                        principalTable: "EquityListing",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "EquityListingCompanySymbolStart",
                columns: table => new
                {
                    EquityListingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Ticker = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    StartsOn = table.Column<DateOnly>(type: "date", nullable: true),
                    Unresolved = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ClosedEquityListingId = table.Column<Guid>(type: "uuid", nullable: true),
                    ProvenCusips = table.Column<List<string>>(type: "text[]", nullable: true),
                    FirstOwnDay = table.Column<DateOnly>(type: "date", nullable: true),
                    QuestionedBefore = table.Column<DateOnly>(type: "date", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OwedBefore = table.Column<DateOnly>(type: "date", nullable: true),
                    WithdrawnFrom = table.Column<DateOnly>(type: "date", nullable: true),
                    FailsSkippedFrom = table.Column<DateOnly>(type: "date", nullable: true),
                    FailsReadCusips = table.Column<List<string>>(type: "text[]", nullable: true),
                    MovedRows = table.Column<int>(type: "integer", nullable: false),
                    IdenticalDuplicates = table.Column<int>(type: "integer", nullable: false),
                    ConflictingDuplicates = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquityListingCompanySymbolStart", x => new { x.EquityListingId, x.Ticker });
                    table.ForeignKey(
                        name: "FK_EquityListingCompanySymbolStart_EquityListing_ClosedEquityL~",
                        column: x => x.ClosedEquityListingId,
                        principalTable: "EquityListing",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_EquityListingCompanySymbolStart_EquityListing_EquityListing~",
                        column: x => x.EquityListingId,
                        principalTable: "EquityListing",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EquityListingCompanySymbolRows_ClosedEquityListingId",
                table: "EquityListingCompanySymbolRows",
                column: "ClosedEquityListingId");

            migrationBuilder.CreateIndex(
                name: "IX_EquityListingCompanySymbolRows_EquityListingId_Ticker",
                table: "EquityListingCompanySymbolRows",
                columns: new[] { "EquityListingId", "Ticker" });

            migrationBuilder.CreateIndex(
                name: "IX_EquityListingCompanySymbolStart_ClosedEquityListingId",
                table: "EquityListingCompanySymbolStart",
                column: "ClosedEquityListingId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CompanySymbolCheck");

            migrationBuilder.DropTable(
                name: "EquityListingCompanySymbolRows");

            migrationBuilder.DropTable(
                name: "EquityListingCompanySymbolStart");
        }
    }
}
