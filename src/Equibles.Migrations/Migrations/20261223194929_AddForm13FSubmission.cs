using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddForm13FSubmission : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Form13FSubmission",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FilerCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ReportDate = table.Column<DateOnly>(type: "date", nullable: false),
                    FilingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    IsAmendment = table.Column<bool>(type: "boolean", nullable: false),
                    AmendmentType = table.Column<int>(type: "integer", nullable: true),
                    DataSetFileName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Form13FSubmission", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Form13FSubmission_AccessionNumber",
                table: "Form13FSubmission",
                column: "AccessionNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Form13FSubmission_DataSetFileName",
                table: "Form13FSubmission",
                column: "DataSetFileName");

            migrationBuilder.CreateIndex(
                name: "IX_Form13FSubmission_FilerCik_ReportDate",
                table: "Form13FSubmission",
                columns: new[] { "FilerCik", "ReportDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Form13FSubmission");
        }
    }
}
