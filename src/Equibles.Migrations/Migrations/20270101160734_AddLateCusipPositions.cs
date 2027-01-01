using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddLateCusipPositions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HoldingsLateRecoveryFiling",
                columns: table => new
                {
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HoldingsLateRecoveryFiling", x => new { x.EquityIssuerId, x.AccessionNumber });
                    table.ForeignKey(
                        name: "FK_HoldingsLateRecoveryFiling_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LateCusipPosition",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Cusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    ShareType = table.Column<int>(type: "integer", nullable: false),
                    OptionType = table.Column<int>(type: "integer", nullable: true),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    EquitySecurityId = table.Column<Guid>(type: "uuid", nullable: true),
                    InstitutionalHolderId = table.Column<Guid>(type: "uuid", nullable: true),
                    FilerCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    FilingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ReportDate = table.Column<DateOnly>(type: "date", nullable: false),
                    IsAmendment = table.Column<bool>(type: "boolean", nullable: false),
                    IsAddition = table.Column<bool>(type: "boolean", nullable: false),
                    IsLate = table.Column<bool>(type: "boolean", nullable: false),
                    SourceComplete = table.Column<bool>(type: "boolean", nullable: false),
                    Repaired = table.Column<bool>(type: "boolean", nullable: false),
                    CheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    IsApplied = table.Column<bool>(type: "boolean", nullable: false),
                    SupersededBy = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    SupersededByAddition = table.Column<bool>(type: "boolean", nullable: true),
                    DisplacedAccession = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    DisplacedFilingDate = table.Column<DateOnly>(type: "date", nullable: true),
                    SeriesId = table.Column<Guid>(type: "uuid", nullable: true),
                    DecisionVersion = table.Column<long>(type: "bigint", nullable: true),
                    Reason = table.Column<int>(type: "integer", nullable: false),
                    CarriesOffPrice = table.Column<bool>(type: "boolean", nullable: false),
                    LiveCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    LivePrice = table.Column<decimal>(type: "numeric", nullable: true),
                    PriorPrice = table.Column<decimal>(type: "numeric", nullable: true),
                    RawShares = table.Column<long>(type: "bigint", nullable: false),
                    RawValue = table.Column<long>(type: "bigint", nullable: true),
                    InDollars = table.Column<bool>(type: "boolean", nullable: false),
                    UnitCorroborated = table.Column<bool>(type: "boolean", nullable: false),
                    SplitFactor = table.Column<decimal>(type: "numeric", nullable: true),
                    AdjustedShares = table.Column<long>(type: "bigint", nullable: false),
                    PublishedShares = table.Column<long>(type: "bigint", nullable: false),
                    PublishedFiledValue = table.Column<long>(type: "bigint", nullable: true),
                    PublishedValue = table.Column<long>(type: "bigint", nullable: false),
                    StoredCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    ListedTicker = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    SourceLegs = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LateCusipPosition", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LateCusipPosition_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_HoldingsLateRecoveryFiling_AccessionNumber",
                table: "HoldingsLateRecoveryFiling",
                column: "AccessionNumber");

            migrationBuilder.CreateIndex(
                name: "IX_LateCusipPosition_AccessionNumber_Cusip_ShareType_OptionType",
                table: "LateCusipPosition",
                columns: new[] { "AccessionNumber", "Cusip", "ShareType", "OptionType" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_LateCusipPosition_Cusip_ReportDate",
                table: "LateCusipPosition",
                columns: new[] { "Cusip", "ReportDate" });

            migrationBuilder.CreateIndex(
                name: "IX_LateCusipPosition_EquityIssuerId_Cusip_ReportDate",
                table: "LateCusipPosition",
                columns: new[] { "EquityIssuerId", "Cusip", "ReportDate" });

            migrationBuilder.CreateIndex(
                name: "IX_LateCusipPosition_FilerCik_ReportDate_FilingDate",
                table: "LateCusipPosition",
                columns: new[] { "FilerCik", "ReportDate", "FilingDate" });

            migrationBuilder.CreateIndex(
                name: "IX_LateCusipPosition_IsLate_CheckedAt",
                table: "LateCusipPosition",
                columns: new[] { "IsLate", "CheckedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "HoldingsLateRecoveryFiling");

            migrationBuilder.DropTable(
                name: "LateCusipPosition");
        }
    }
}
