using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFinancialConceptCalculation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FinancialConceptCalculation",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    Role = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    ParentConceptId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChildConceptId = table.Column<Guid>(type: "uuid", nullable: false),
                    Weight = table.Column<decimal>(type: "numeric", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FinancialConceptCalculation", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FinancialConceptCalculation_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_FinancialConceptCalculation_FinancialConcept_ChildConceptId",
                        column: x => x.ChildConceptId,
                        principalTable: "FinancialConcept",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FinancialConceptCalculation_FinancialConcept_ParentConceptId",
                        column: x => x.ParentConceptId,
                        principalTable: "FinancialConcept",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FinancialConceptCalculation_ChildConceptId",
                table: "FinancialConceptCalculation",
                column: "ChildConceptId");

            migrationBuilder.CreateIndex(
                name: "IX_FinancialConceptCalculation_DocumentId_Role_ParentConceptId~",
                table: "FinancialConceptCalculation",
                columns: new[] { "DocumentId", "Role", "ParentConceptId", "ChildConceptId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FinancialConceptCalculation_ParentConceptId",
                table: "FinancialConceptCalculation",
                column: "ParentConceptId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FinancialConceptCalculation");
        }
    }
}
