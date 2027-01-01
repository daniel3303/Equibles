using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddLateCusipSeries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_LateCusipQuarter_CusipHandoverCandidate_CandidateId",
                table: "LateCusipQuarter");

            migrationBuilder.RenameColumn(
                name: "CandidateId",
                table: "LateCusipQuarter",
                newName: "SeriesId");

            migrationBuilder.CreateTable(
                name: "LateCusipSeries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Cusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    IsConverted = table.Column<bool>(type: "boolean", nullable: false),
                    LastSettledOn = table.Column<DateOnly>(type: "date", nullable: true),
                    QuarterBefore = table.Column<DateOnly>(type: "date", nullable: true),
                    QuarterAfter = table.Column<DateOnly>(type: "date", nullable: true),
                    ChainCusips = table.Column<List<string>>(type: "text[]", nullable: true),
                    ChainStartsOn = table.Column<List<DateOnly>>(type: "date[]", nullable: true),
                    ChainStatus = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    DecisionVersion = table.Column<long>(type: "bigint", nullable: false),
                    StopsBefore = table.Column<DateOnly>(type: "date", nullable: true),
                    SplitEvidence = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreationTime = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LateCusipSeries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LateCusipSeries_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            // The stored quarter-ends are keyed by candidate. Each candidate that has some becomes the series
            // of its number under its own id, so they keep their key. No pass has confirmed the reads for a
            // series yet, so it stops at its first quarter-end until one does.
            migrationBuilder.Sql(
                """
                INSERT INTO "LateCusipSeries" ("Id", "EquityIssuerId", "Cusip", "IsActive", "IsConverted",
                    "LastSettledOn", "QuarterBefore", "QuarterAfter", "ChainCusips", "ChainStartsOn",
                    "ChainStatus", "DecisionVersion", "StopsBefore", "CreationTime")
                SELECT candidate."Id", candidate."EquityIssuerId", candidate."Cusip",
                    candidate."ClosedOn" IS NULL, FALSE, candidate."LastSettledOn",
                    candidate."QuarterBefore", candidate."QuarterAfter", candidate."ChainCusips",
                    candidate."ChainStartsOn", 'Complete', 1,
                    (date_trunc('quarter', candidate."LastSettledOn" + 1)
                        + interval '3 months' - interval '1 day')::date,
                    now()
                FROM "CusipHandoverCandidate" candidate
                WHERE EXISTS (
                    SELECT 1 FROM "LateCusipQuarter" quarter WHERE quarter."SeriesId" = candidate."Id"
                );
                """);

            migrationBuilder.CreateIndex(
                name: "IX_LateCusipSeries_Cusip",
                table: "LateCusipSeries",
                column: "Cusip",
                unique: true,
                filter: "\"IsConverted\" AND \"IsActive\"");

            migrationBuilder.CreateIndex(
                name: "IX_LateCusipSeries_EquityIssuerId_Cusip",
                table: "LateCusipSeries",
                columns: new[] { "EquityIssuerId", "Cusip" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_LateCusipQuarter_LateCusipSeries_SeriesId",
                table: "LateCusipQuarter",
                column: "SeriesId",
                principalTable: "LateCusipSeries",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_LateCusipQuarter_LateCusipSeries_SeriesId",
                table: "LateCusipQuarter");

            // Back to the candidate of the same number. An alias nothing offers has none to go back to.
            migrationBuilder.Sql(
                """
                UPDATE "LateCusipQuarter" quarter SET "SeriesId" = candidate."Id"
                FROM "LateCusipSeries" series
                JOIN "CusipHandoverCandidate" candidate
                    ON candidate."EquityIssuerId" = series."EquityIssuerId"
                    AND candidate."Cusip" = series."Cusip"
                WHERE series."Id" = quarter."SeriesId";

                DELETE FROM "LateCusipQuarter" quarter
                WHERE NOT EXISTS (
                    SELECT 1 FROM "CusipHandoverCandidate" candidate
                    WHERE candidate."Id" = quarter."SeriesId"
                );
                """);

            migrationBuilder.DropTable(
                name: "LateCusipSeries");

            migrationBuilder.RenameColumn(
                name: "SeriesId",
                table: "LateCusipQuarter",
                newName: "CandidateId");

            migrationBuilder.AddForeignKey(
                name: "FK_LateCusipQuarter_CusipHandoverCandidate_CandidateId",
                table: "LateCusipQuarter",
                column: "CandidateId",
                principalTable: "CusipHandoverCandidate",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
