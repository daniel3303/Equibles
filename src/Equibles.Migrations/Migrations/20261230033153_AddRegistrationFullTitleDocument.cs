using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddRegistrationFullTitleDocument : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "FullTitleDocumentId",
                table: "IssuerSecurityRegistration",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "FullTitleXbrlContentId",
                table: "IssuerSecurityRegistration",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FullTitleDocumentId",
                table: "IssuerSecurityRegistration");

            migrationBuilder.DropColumn(
                name: "FullTitleXbrlContentId",
                table: "IssuerSecurityRegistration");
        }
    }
}
