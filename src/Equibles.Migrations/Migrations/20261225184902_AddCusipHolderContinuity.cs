using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddCusipHolderContinuity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CusipHolderContinuity",
                columns: table => new
                {
                    CandidateId = table.Column<Guid>(type: "uuid", nullable: false),
                    ComparedCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false),
                    QuarterBefore = table.Column<DateOnly>(type: "date", nullable: false),
                    QuarterAfter = table.Column<DateOnly>(type: "date", nullable: false),
                    ComparedFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    Before = table.Column<int>(type: "integer", nullable: false),
                    After = table.Column<int>(type: "integer", nullable: false),
                    Common = table.Column<int>(type: "integer", nullable: false),
                    SameCount = table.Column<int>(type: "integer", nullable: false),
                    AtRatio = table.Column<int>(type: "integer", nullable: false),
                    Ratio = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Contradicted = table.Column<bool>(type: "boolean", nullable: false),
                    Shown = table.Column<bool>(type: "boolean", nullable: false),
                    ShownForSuccession = table.Column<bool>(type: "boolean", nullable: false),
                    CancelledShare = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    MovedOn = table.Column<DateOnly>(type: "date", nullable: true),
                    MovedBefore = table.Column<int>(type: "integer", nullable: true),
                    MovedAfter = table.Column<int>(type: "integer", nullable: true),
                    MovedCommon = table.Column<int>(type: "integer", nullable: true),
                    MovedSameCount = table.Column<int>(type: "integer", nullable: true),
                    MovedAtRatio = table.Column<int>(type: "integer", nullable: true),
                    MovedRatio = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    MovedContradicted = table.Column<bool>(type: "boolean", nullable: true),
                    MovedShown = table.Column<bool>(type: "boolean", nullable: true),
                    MovedShownForSuccession = table.Column<bool>(type: "boolean", nullable: true),
                    MovedCancelledShare = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    ReadsMoved = table.Column<bool>(type: "boolean", nullable: false),
                    MostFilersBefore = table.Column<int>(type: "integer", nullable: false),
                    QuartersInUseBefore = table.Column<int>(type: "integer", nullable: false),
                    AreHeldTogether = table.Column<bool>(type: "boolean", nullable: false),
                    MostFilersAtEnd = table.Column<int>(type: "integer", nullable: false),
                    IsUsedLate = table.Column<bool>(type: "boolean", nullable: false),
                    LateFilers = table.Column<int>(type: "integer", nullable: false),
                    LateQuarters = table.Column<int>(type: "integer", nullable: false),
                    OldQuarters = table.Column<int>(type: "integer", nullable: false),
                    RuleVersion = table.Column<int>(type: "integer", nullable: false),
                    ComputedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ArchivesReadThrough = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CusipHolderContinuity", x => new { x.CandidateId, x.ComparedCusip });
                    table.ForeignKey(
                        name: "FK_CusipHolderContinuity_CusipHandoverCandidate_CandidateId",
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
                name: "CusipHolderContinuity");
        }
    }
}
