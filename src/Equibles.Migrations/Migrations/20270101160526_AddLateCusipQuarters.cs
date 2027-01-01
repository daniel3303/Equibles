using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddLateCusipQuarters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<List<string>>(
                name: "ChainCusips",
                table: "CusipHandoverCandidate",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<List<DateOnly>>(
                name: "ChainStartsOn",
                table: "CusipHandoverCandidate",
                type: "date[]",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "LateCusipQuarter",
                columns: table => new
                {
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: false),
                    ReportDate = table.Column<DateOnly>(type: "date", nullable: false),
                    LiveCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    IsFirstQuarter = table.Column<bool>(type: "boolean", nullable: false),
                    LateFilers = table.Column<int>(type: "integer", nullable: false),
                    LiveFilers = table.Column<int>(type: "integer", nullable: false),
                    LivePriceFilers = table.Column<int>(type: "integer", nullable: false),
                    FilersWithBoth = table.Column<int>(type: "integer", nullable: false),
                    LivePrice = table.Column<decimal>(type: "numeric(28,6)", precision: 28, scale: 6, nullable: true),
                    UntestedReason = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    PricedRows = table.Column<int>(type: "integer", nullable: false),
                    StaleRows = table.Column<int>(type: "integer", nullable: false),
                    FitRows = table.Column<int>(type: "integer", nullable: false),
                    GroupSize = table.Column<int>(type: "integer", nullable: false),
                    GroupPrice = table.Column<decimal>(type: "numeric(28,6)", precision: 28, scale: 6, nullable: true),
                    IsTested = table.Column<bool>(type: "boolean", nullable: false),
                    IsBreached = table.Column<bool>(type: "boolean", nullable: false),
                    IsClean = table.Column<bool>(type: "boolean", nullable: false),
                    IsHeld = table.Column<bool>(type: "boolean", nullable: false),
                    SplitFactor = table.Column<decimal>(type: "numeric(28,6)", precision: 28, scale: 6, nullable: true),
                    UnitsConverted = table.Column<int>(type: "integer", nullable: false),
                    UnitsUnclear = table.Column<int>(type: "integer", nullable: false),
                    NearestPricedRows = table.Column<int>(type: "integer", nullable: false),
                    NearestStaleRows = table.Column<int>(type: "integer", nullable: false),
                    NearestFitRows = table.Column<int>(type: "integer", nullable: false),
                    NearestGroupSize = table.Column<int>(type: "integer", nullable: false),
                    NearestGroupPrice = table.Column<decimal>(type: "numeric(28,6)", precision: 28, scale: 6, nullable: true),
                    NearestIsTested = table.Column<bool>(type: "boolean", nullable: false),
                    NearestIsBreached = table.Column<bool>(type: "boolean", nullable: false),
                    NearestIsClean = table.Column<bool>(type: "boolean", nullable: false),
                    NearestIsHeld = table.Column<bool>(type: "boolean", nullable: false),
                    ReadingsDiffer = table.Column<bool>(type: "boolean", nullable: false),
                    ArchivesReadThrough = table.Column<DateOnly>(type: "date", nullable: false),
                    RuleVersion = table.Column<int>(type: "integer", nullable: false),
                    ComputedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LateCusipQuarter", x => new { x.CandidateId, x.ReportDate });
                    table.ForeignKey(
                        name: "FK_LateCusipQuarter_CusipHandoverCandidate_CandidateId",
                        column: x => x.CandidateId,
                        principalTable: "CusipHandoverCandidate",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LateCusipQuarter");

            migrationBuilder.DropColumn(
                name: "ChainCusips",
                table: "CusipHandoverCandidate");

            migrationBuilder.DropColumn(
                name: "ChainStartsOn",
                table: "CusipHandoverCandidate");
        }
    }
}
