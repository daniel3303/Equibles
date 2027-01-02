using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFactPresentationConflicts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FactPresentationConflict",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    FinancialConceptId = table.Column<Guid>(type: "uuid", nullable: false),
                    Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DimensionsKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Axis = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    XbrlContentId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContextId = table.Column<string>(type: "text", nullable: false),
                    FiledMember = table.Column<string>(type: "text", nullable: false),
                    PresentedMember = table.Column<string>(type: "text", nullable: true),
                    PresentedLabel = table.Column<string>(type: "text", nullable: true),
                    FiledValue = table.Column<decimal>(type: "numeric", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RuleVersion = table.Column<int>(type: "integer", nullable: false),
                    DetectedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Evidence = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FactPresentationConflict", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FactPresentationConflict_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_FactPresentationConflict_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FactPresentationConflict_FinancialConcept_FinancialConceptId",
                        column: x => x.FinancialConceptId,
                        principalTable: "FinancialConcept",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FilingPresentationCheck",
                columns: table => new
                {
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    XbrlContentId = table.Column<Guid>(type: "uuid", nullable: false),
                    RuleVersion = table.Column<int>(type: "integer", nullable: false),
                    Verdict = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    AttemptRuleVersion = table.Column<int>(type: "integer", nullable: false),
                    AttemptXbrlContentId = table.Column<Guid>(type: "uuid", nullable: true),
                    AttemptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    JudgedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FactsJudged = table.Column<int>(type: "integer", nullable: false),
                    LabelsMatched = table.Column<int>(type: "integer", nullable: false),
                    DirectConflicts = table.Column<int>(type: "integer", nullable: false),
                    PropagatedWithheld = table.Column<int>(type: "integer", nullable: false),
                    SuspectedCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FilingPresentationCheck", x => x.DocumentId);
                    table.ForeignKey(
                        name: "FK_FilingPresentationCheck_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FactPresentationConflict_DocumentId",
                table: "FactPresentationConflict",
                column: "DocumentId");

            migrationBuilder.CreateIndex(
                name: "IX_FactPresentationConflict_EquityIssuerId_Axis",
                table: "FactPresentationConflict",
                columns: new[] { "EquityIssuerId", "Axis" });

            migrationBuilder.CreateIndex(
                name: "IX_FactPresentationConflict_FactKeyAxis",
                table: "FactPresentationConflict",
                columns: new[] { "EquityIssuerId", "FinancialConceptId", "Unit", "PeriodStart", "PeriodEnd", "AccessionNumber", "DimensionsKey", "Axis" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FactPresentationConflict_FinancialConceptId",
                table: "FactPresentationConflict",
                column: "FinancialConceptId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FactPresentationConflict");

            migrationBuilder.DropTable(
                name: "FilingPresentationCheck");
        }
    }
}
