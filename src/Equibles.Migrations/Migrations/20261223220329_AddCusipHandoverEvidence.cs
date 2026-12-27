using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddCusipHandoverEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CusipArchiveFiling",
                columns: table => new
                {
                    Cusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FilerCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ReportDate = table.Column<DateOnly>(type: "date", nullable: false),
                    FilingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    IsAmendment = table.Column<bool>(type: "boolean", nullable: false),
                    IsRestated = table.Column<bool>(type: "boolean", nullable: false),
                    PositionsRead = table.Column<bool>(type: "boolean", nullable: false),
                    Shares = table.Column<long>(type: "bigint", nullable: true),
                    FiledValue = table.Column<long>(type: "bigint", nullable: true),
                    TitleOfClass = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CusipArchiveFiling", x => new { x.Cusip, x.AccessionNumber });
                });

            migrationBuilder.CreateTable(
                name: "CusipArchiveRead",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Cusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    ReportDate = table.Column<DateOnly>(type: "date", nullable: true),
                    ReadThrough = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CusipArchiveRead", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CusipHandoverCandidate",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Cusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    Symbol = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    IsStated = table.Column<bool>(type: "boolean", nullable: false),
                    IsContinued = table.Column<bool>(type: "boolean", nullable: false),
                    FirstSettledOn = table.Column<DateOnly>(type: "date", nullable: false),
                    LastSettledOn = table.Column<DateOnly>(type: "date", nullable: false),
                    NextCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    NextStartsOn = table.Column<DateOnly>(type: "date", nullable: true),
                    NextCusipAtQuarterAfter = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    QuarterBefore = table.Column<DateOnly>(type: "date", nullable: false),
                    QuarterAfter = table.Column<DateOnly>(type: "date", nullable: false),
                    ComparedCusips = table.Column<List<string>>(type: "text[]", nullable: true),
                    OldClass = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    IsNotCommon = table.Column<bool>(type: "boolean", nullable: false),
                    RuleVersion = table.Column<int>(type: "integer", nullable: false),
                    FirstSeenOn = table.Column<DateOnly>(type: "date", nullable: false),
                    LastSeenOn = table.Column<DateOnly>(type: "date", nullable: false),
                    ClosedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    ClosedReason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CusipHandoverCandidate", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CusipHandoverCandidate_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CusipSubjectFiling",
                columns: table => new
                {
                    Cusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FilingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Form = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Ciks = table.Column<List<string>>(type: "text[]", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CusipSubjectFiling", x => new { x.Cusip, x.AccessionNumber });
                });

            migrationBuilder.CreateTable(
                name: "CusipSubjectRead",
                columns: table => new
                {
                    Cusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AttemptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StatedTotal = table.Column<int>(type: "integer", nullable: true),
                    ReadThrough = table.Column<DateOnly>(type: "date", nullable: true),
                    ReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CusipSubjectRead", x => x.Cusip);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CusipArchiveRead_Cusip_ReportDate",
                table: "CusipArchiveRead",
                columns: new[] { "Cusip", "ReportDate" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_CusipHandoverCandidate_Cusip",
                table: "CusipHandoverCandidate",
                column: "Cusip");

            migrationBuilder.CreateIndex(
                name: "IX_CusipHandoverCandidate_EquityIssuerId_Cusip",
                table: "CusipHandoverCandidate",
                columns: new[] { "EquityIssuerId", "Cusip" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CusipArchiveFiling");

            migrationBuilder.DropTable(
                name: "CusipArchiveRead");

            migrationBuilder.DropTable(
                name: "CusipHandoverCandidate");

            migrationBuilder.DropTable(
                name: "CusipSubjectFiling");

            migrationBuilder.DropTable(
                name: "CusipSubjectRead");
        }
    }
}
