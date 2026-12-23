using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddDocumentFundSections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DocumentFundSection",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    SeriesId = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    StartPosition = table.Column<int>(type: "integer", nullable: false),
                    EndPosition = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentFundSection", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DocumentFundSection_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DocumentFundSeries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    SeriesId = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ClassIds = table.Column<List<string>>(type: "text[]", nullable: true),
                    ClassNames = table.Column<List<string>>(type: "text[]", nullable: true),
                    ClassTickers = table.Column<List<string>>(type: "text[]", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentFundSeries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DocumentFundSeries_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentFundSection_DocumentId_StartPosition",
                table: "DocumentFundSection",
                columns: new[] { "DocumentId", "StartPosition" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentFundSection_SeriesId_DocumentId",
                table: "DocumentFundSection",
                columns: new[] { "SeriesId", "DocumentId" });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentFundSeries_DocumentId_SeriesId",
                table: "DocumentFundSeries",
                columns: new[] { "DocumentId", "SeriesId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentFundSeries_SeriesId",
                table: "DocumentFundSeries",
                column: "SeriesId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DocumentFundSection");

            migrationBuilder.DropTable(
                name: "DocumentFundSeries");
        }
    }
}
