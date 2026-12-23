using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddClassTitleReadStatus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ClassTitleFailedReads",
                table: "BeneficialOwnershipFiling",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ClassTitleReadStatus",
                table: "BeneficialOwnershipFiling",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ClassTitleRetryAt",
                table: "BeneficialOwnershipFiling",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ClassTitleFailedReads",
                table: "BeneficialOwnershipFiling");

            migrationBuilder.DropColumn(
                name: "ClassTitleReadStatus",
                table: "BeneficialOwnershipFiling");

            migrationBuilder.DropColumn(
                name: "ClassTitleRetryAt",
                table: "BeneficialOwnershipFiling");
        }
    }
}
