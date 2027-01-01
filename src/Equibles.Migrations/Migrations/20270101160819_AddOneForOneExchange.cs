using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddOneForOneExchange : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CusipOneForOneShadow",
                columns: table => new
                {
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: false),
                    BaselineVerdict = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    BaselineReason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    BaselineRuleVersion = table.Column<int>(type: "integer", nullable: false),
                    LastSettledOn = table.Column<DateOnly>(type: "date", nullable: false),
                    OldClassKey = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    Predecessor = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    PredecessorCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    PredecessorWitnesses = table.Column<int>(type: "integer", nullable: false),
                    OtherWitnesses = table.Column<int>(type: "integer", nullable: false),
                    IsStatedByAnother = table.Column<bool>(type: "boolean", nullable: false),
                    MarketExit = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ExitOn = table.Column<DateOnly>(type: "date", nullable: true),
                    LastSeenOn = table.Column<DateOnly>(type: "date", nullable: false),
                    OwnNumbers = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    OwnCusipEnded = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    OwnCusipEndedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    Solvency = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    BankruptcyOn = table.Column<DateOnly>(type: "date", nullable: true),
                    Holders = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ComparedCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    CommonFilers = table.Column<int>(type: "integer", nullable: true),
                    SameCount = table.Column<int>(type: "integer", nullable: true),
                    AreHeldTogether = table.Column<bool>(type: "boolean", nullable: false),
                    IsUsedLate = table.Column<bool>(type: "boolean", nullable: false),
                    LatePositions = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    LateSequence = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    LateQuarters = table.Column<int>(type: "integer", nullable: false),
                    HeldQuarters = table.Column<int>(type: "integer", nullable: false),
                    LateStopsBefore = table.Column<DateOnly>(type: "date", nullable: true),
                    Exchange = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    VerifiedFilings = table.Column<int>(type: "integer", nullable: false),
                    ContraryFilings = table.Column<int>(type: "integer", nullable: false),
                    UnreadableFilings = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RuleVersion = table.Column<int>(type: "integer", nullable: false),
                    JudgedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CusipOneForOneShadow", x => x.CandidateId);
                    table.ForeignKey(
                        name: "FK_CusipOneForOneShadow_CusipHandoverCandidate_CandidateId",
                        column: x => x.CandidateId,
                        principalTable: "CusipHandoverCandidate",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CusipReorgExchangeEvidence",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Cusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    PredecessorCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    OldClassKey = table.Column<string>(type: "character varying(48)", maxLength: 48, nullable: true),
                    LastSettledOn = table.Column<DateOnly>(type: "date", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Form = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FiledDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Excerpt = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Parties = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    ShareClasses = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    EffectiveDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReaderVersion = table.Column<int>(type: "integer", nullable: false),
                    ValidatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreationTime = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CusipReorgExchangeEvidence", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CusipReorgExchangeEvidence_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CusipReorgExchangeEvidence_EquityIssuerId_Cusip_AccessionNu~",
                table: "CusipReorgExchangeEvidence",
                columns: new[] { "EquityIssuerId", "Cusip", "AccessionNumber" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CusipOneForOneShadow");

            migrationBuilder.DropTable(
                name: "CusipReorgExchangeEvidence");
        }
    }
}
