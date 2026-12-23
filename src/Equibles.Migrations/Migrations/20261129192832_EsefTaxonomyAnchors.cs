using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class EsefTaxonomyAnchors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EsefTaxonomyRead",
                columns: table => new
                {
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    ReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Failure = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EsefTaxonomyRead", x => x.DocumentId);
                    table.ForeignKey(
                        name: "FK_EsefTaxonomyRead_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "FinancialConceptAnchor",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    FinancialConceptId = table.Column<Guid>(type: "uuid", nullable: false),
                    IfrsConceptId = table.Column<Guid>(type: "uuid", nullable: false),
                    IfrsIsWider = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FinancialConceptAnchor", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FinancialConceptAnchor_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_FinancialConceptAnchor_FinancialConcept_FinancialConceptId",
                        column: x => x.FinancialConceptId,
                        principalTable: "FinancialConcept",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FinancialConceptAnchor_FinancialConcept_IfrsConceptId",
                        column: x => x.IfrsConceptId,
                        principalTable: "FinancialConcept",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EsefTaxonomyRead_Version",
                table: "EsefTaxonomyRead",
                column: "Version");

            migrationBuilder.CreateIndex(
                name: "IX_FinancialConceptAnchor_DocumentId_FinancialConceptId_IfrsCo~",
                table: "FinancialConceptAnchor",
                columns: new[] { "DocumentId", "FinancialConceptId", "IfrsConceptId", "IfrsIsWider" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FinancialConceptAnchor_FinancialConceptId",
                table: "FinancialConceptAnchor",
                column: "FinancialConceptId");

            migrationBuilder.CreateIndex(
                name: "IX_FinancialConceptAnchor_IfrsConceptId",
                table: "FinancialConceptAnchor",
                column: "IfrsConceptId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EsefTaxonomyRead");

            migrationBuilder.DropTable(
                name: "FinancialConceptAnchor");
        }
    }
}
