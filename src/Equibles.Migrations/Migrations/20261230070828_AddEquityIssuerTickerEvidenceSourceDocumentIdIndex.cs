using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddEquityIssuerTickerEvidenceSourceDocumentIdIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_EquityIssuerTickerEvidence_SourceDocumentId",
                table: "EquityIssuerTickerEvidence",
                column: "SourceDocumentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EquityIssuerTickerEvidence_SourceDocumentId",
                table: "EquityIssuerTickerEvidence");
        }
    }
}
