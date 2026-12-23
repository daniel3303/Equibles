using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddEquityIssuerPreviousPresentation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "PreviousEquityListingId",
                table: "EquityIssuerPresentation",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_EquityIssuerPresentation_PreviousEquityListingId",
                table: "EquityIssuerPresentation",
                column: "PreviousEquityListingId");

            migrationBuilder.AddForeignKey(
                name: "FK_EquityIssuerPresentation_EquityListing_PreviousEquityListin~",
                table: "EquityIssuerPresentation",
                column: "PreviousEquityListingId",
                principalTable: "EquityListing",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_EquityIssuerPresentation_EquityListing_PreviousEquityListin~",
                table: "EquityIssuerPresentation");

            migrationBuilder.DropIndex(
                name: "IX_EquityIssuerPresentation_PreviousEquityListingId",
                table: "EquityIssuerPresentation");

            migrationBuilder.DropColumn(
                name: "PreviousEquityListingId",
                table: "EquityIssuerPresentation");
        }
    }
}
