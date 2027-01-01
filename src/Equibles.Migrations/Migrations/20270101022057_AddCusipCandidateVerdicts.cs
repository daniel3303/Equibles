using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddCusipCandidateVerdicts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CusipCandidateVerdict",
                columns: table => new
                {
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: false),
                    Verdict = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ProofKind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    HandoverPath = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    NextCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    NextStartsOn = table.Column<DateOnly>(type: "date", nullable: true),
                    MainClass = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    SubjectCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    OwnWitnesses = table.Column<int>(type: "integer", nullable: false),
                    OtherWitnesses = table.Column<int>(type: "integer", nullable: false),
                    RestsOnSearchOnly = table.Column<bool>(type: "boolean", nullable: false),
                    PredecessorCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    HasNoPredecessor = table.Column<bool>(type: "boolean", nullable: false),
                    BankruptcyOn = table.Column<DateOnly>(type: "date", nullable: true),
                    ComparedCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    WaitsFor = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    Bar = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ReasonIfShown = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ReasonIfNotShown = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    RatioExplainedBy = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Unread = table.Column<string>(type: "character varying(96)", maxLength: 96, nullable: false),
                    RuleVersion = table.Column<int>(type: "integer", nullable: false),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CusipCandidateVerdict", x => x.CandidateId);
                    table.ForeignKey(
                        name: "FK_CusipCandidateVerdict_CusipHandoverCandidate_CandidateId",
                        column: x => x.CandidateId,
                        principalTable: "CusipHandoverCandidate",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RegistrantFilingListRead",
                columns: table => new
                {
                    Cik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    AttemptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReadThrough = table.Column<DateOnly>(type: "date", nullable: true),
                    EightKs = table.Column<List<DateOnly>>(type: "date[]", nullable: true),
                    Bankruptcies = table.Column<List<DateOnly>>(type: "date[]", nullable: true),
                    SuccessionNotices = table.Column<List<DateOnly>>(type: "date[]", nullable: true),
                    Exits = table.Column<List<DateOnly>>(type: "date[]", nullable: true),
                    FirstPeriodicOn = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RegistrantFilingListRead", x => x.Cik);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CusipCandidateVerdict");

            migrationBuilder.DropTable(
                name: "RegistrantFilingListRead");
        }
    }
}
