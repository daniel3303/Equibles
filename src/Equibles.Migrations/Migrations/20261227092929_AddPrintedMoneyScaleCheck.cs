using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddPrintedMoneyScaleCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PrintedMoneyScaleCheck",
                columns: table => new
                {
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    XbrlContentId = table.Column<Guid>(type: "uuid", nullable: false),
                    RuleVersion = table.Column<int>(type: "integer", nullable: false),
                    Verdict = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Factor = table.Column<int>(type: "integer", nullable: false),
                    Figures = table.Column<int>(type: "integer", nullable: false),
                    Bound = table.Column<int>(type: "integer", nullable: false),
                    Agreeing = table.Column<int>(type: "integer", nullable: false),
                    Contradicting = table.Column<int>(type: "integer", nullable: false),
                    ContradictingStatements = table.Column<int>(type: "integer", nullable: false),
                    ContradictingInstants = table.Column<int>(type: "integer", nullable: false),
                    ContradictingPeriods = table.Column<int>(type: "integer", nullable: false),
                    Examples = table.Column<string>(type: "jsonb", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    JudgedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PerShare = table.Column<string>(type: "jsonb", nullable: true),
                    PerShareVersion = table.Column<int>(type: "integer", nullable: true),
                    PerShareContentId = table.Column<Guid>(type: "uuid", nullable: true),
                    PerShareAttempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PrintedMoneyScaleCheck", x => x.DocumentId);
                    table.ForeignKey(
                        name: "FK_PrintedMoneyScaleCheck_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PrintedMoneyScaleCheck");
        }
    }
}
