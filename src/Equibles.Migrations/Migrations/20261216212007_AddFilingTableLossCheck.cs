using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFilingTableLossCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FilingTableLossCheck",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    DetectorVersion = table.Column<int>(type: "integer", nullable: false),
                    ContentId = table.Column<Guid>(type: "uuid", nullable: false),
                    OriginalContentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Tables = table.Column<int>(type: "integer", nullable: false),
                    AffectedTables = table.Column<int>(type: "integer", nullable: false),
                    LostFigures = table.Column<int>(type: "integer", nullable: false),
                    LostPeriods = table.Column<int>(type: "integer", nullable: false),
                    LostHeadings = table.Column<int>(type: "integer", nullable: false),
                    LostLabels = table.Column<int>(type: "integer", nullable: false),
                    LostScales = table.Column<int>(type: "integer", nullable: false),
                    StoredOnlyTables = table.Column<int>(type: "integer", nullable: false),
                    StoredOnlyFigures = table.Column<int>(type: "integer", nullable: false),
                    StoredOnlyLines = table.Column<int>(type: "integer", nullable: false),
                    FindingCount = table.Column<int>(type: "integer", nullable: false),
                    Findings = table.Column<string>(type: "jsonb", nullable: true),
                    Reason = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    SizeLimit = table.Column<long>(type: "bigint", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    CheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FilingTableLossCheck", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FilingTableLossCheck_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FilingTableLossCheck_DetectorVersion_Outcome",
                table: "FilingTableLossCheck",
                columns: new[] { "DetectorVersion", "Outcome" });

            migrationBuilder.CreateIndex(
                name: "IX_FilingTableLossCheck_DocumentId",
                table: "FilingTableLossCheck",
                column: "DocumentId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FilingTableLossCheck");
        }
    }
}
