using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddInstitutionalFilingHolderQuarter13FIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_InstitutionalFiling_HolderQuarter13F",
                table: "InstitutionalFiling",
                columns: new[] { "InstitutionalHolderId", "ReportDate" },
                filter: "\"FilingType\" = 0")
                .Annotation("Npgsql:CreatedConcurrently", true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InstitutionalFiling_HolderQuarter13F",
                table: "InstitutionalFiling");
        }
    }
}
