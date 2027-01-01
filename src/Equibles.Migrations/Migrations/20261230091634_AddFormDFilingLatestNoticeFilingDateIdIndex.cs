using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFormDFilingLatestNoticeFilingDateIdIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_FormDFiling_LatestNotice_FilingDate_Id",
                table: "FormDFiling",
                columns: new[] { "FilingDate", "Id" },
                filter: "\"IsLatestNotice\"")
                .Annotation("Npgsql:CreatedConcurrently", true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FormDFiling_LatestNotice_FilingDate_Id",
                table: "FormDFiling");
        }
    }
}
