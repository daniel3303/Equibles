using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddSecArchiveDocument : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SecArchiveDocument",
                columns: table => new
                {
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(
                        type: "character varying(20)", maxLength: 20, nullable: false
                    ),
                    FilerCik = table.Column<string>(
                        type: "character varying(10)", maxLength: 10, nullable: false
                    ),
                    Form = table.Column<string>(
                        type: "character varying(32)", maxLength: 32, nullable: false
                    ),
                    FilingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    SentAt = table.Column<DateTime>(
                        type: "timestamp with time zone", nullable: true
                    ),
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SecArchiveDocument", x => x.DocumentId);
                    table.ForeignKey(
                        name: "FK_SecArchiveDocument_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SecArchiveDocument_AccessionNumber",
                table: "SecArchiveDocument",
                column: "AccessionNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SecArchiveDocument_Pending",
                table: "SecArchiveDocument",
                column: "AccessionNumber",
                filter: "\"SentAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SecArchiveDocument");
        }
    }
}
