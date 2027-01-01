using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddShareCountScaleDecision : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ShareCountScaleDecision",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    FinancialConceptId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: true),
                    Unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PeriodType = table.Column<int>(type: "integer", nullable: false),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    FiledValue = table.Column<decimal>(type: "numeric", nullable: false),
                    FiledDecimals = table.Column<int>(type: "integer", nullable: true),
                    FiscalYear = table.Column<int>(type: "integer", nullable: false),
                    FiscalPeriod = table.Column<int>(type: "integer", nullable: false),
                    Form = table.Column<string>(type: "text", nullable: false),
                    FiledDate = table.Column<DateOnly>(type: "date", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Frame = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    DimensionsKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Source = table.Column<int>(type: "integer", nullable: false),
                    Family = table.Column<int>(type: "integer", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<int>(type: "integer", nullable: false),
                    Factor = table.Column<decimal>(type: "numeric", nullable: false),
                    ProvenValue = table.Column<decimal>(type: "numeric", nullable: true),
                    Evidence = table.Column<string>(type: "jsonb", nullable: false),
                    RuleVersion = table.Column<int>(type: "integer", nullable: false),
                    KnownFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    KnownUntil = table.Column<DateOnly>(type: "date", nullable: true),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShareCountScaleDecision", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ShareCountScaleDecision_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ShareCountScaleDecision_FinancialConcept_FinancialConceptId",
                        column: x => x.FinancialConceptId,
                        principalTable: "FinancialConcept",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ShareCountScaleDecision_FinancialConceptId",
                table: "ShareCountScaleDecision",
                column: "FinancialConceptId");

            migrationBuilder.CreateIndex(
                name: "IX_ShareCountScaleDecision_Standing",
                table: "ShareCountScaleDecision",
                columns: new[] { "EquityIssuerId", "FinancialConceptId", "Unit", "PeriodStart", "PeriodEnd", "AccessionNumber", "DimensionsKey", "KnownFrom" },
                unique: true,
                filter: "\"EndedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ShareCountScaleDecision");
        }
    }
}
