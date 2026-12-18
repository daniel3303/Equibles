using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddIssuerCoverNameChangeAndBeneficialOwnershipShareCount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IssuerCoverNameChange",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Form = table.Column<string>(type: "text", nullable: false),
                    FiledDate = table.Column<DateOnly>(type: "date", nullable: false),
                    EventDate = table.Column<DateOnly>(type: "date", nullable: false),
                    RegistrantName = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    FormerName = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IssuerCoverNameChange", x => x.Id);
                    table.ForeignKey(
                        name: "FK_IssuerCoverNameChange_Document_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_IssuerCoverNameChange_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IssuerCoverNameChange_DocumentId",
                table: "IssuerCoverNameChange",
                column: "DocumentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IssuerCoverNameChange_EquityIssuerId_FiledDate",
                table: "IssuerCoverNameChange",
                columns: new[] { "EquityIssuerId", "FiledDate" });

            migrationBuilder.AddColumn<long>(
                name: "IssuerSuppliedSharesOutstanding",
                table: "BeneficialOwnershipFiling",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "IssuerSuppliedSharesOutstandingAsOf",
                table: "BeneficialOwnershipFiling",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SecuritiesClassTitle",
                table: "BeneficialOwnershipFiling",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "XmlParserVersion",
                table: "BeneficialOwnershipFiling",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "IssuerCoverNameChange");

            migrationBuilder.DropColumn(
                name: "IssuerSuppliedSharesOutstanding",
                table: "BeneficialOwnershipFiling");

            migrationBuilder.DropColumn(
                name: "IssuerSuppliedSharesOutstandingAsOf",
                table: "BeneficialOwnershipFiling");

            migrationBuilder.DropColumn(
                name: "SecuritiesClassTitle",
                table: "BeneficialOwnershipFiling");

            migrationBuilder.DropColumn(
                name: "XmlParserVersion",
                table: "BeneficialOwnershipFiling");
        }
    }
}
