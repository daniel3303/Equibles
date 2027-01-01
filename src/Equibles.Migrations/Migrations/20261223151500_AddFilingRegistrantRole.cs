using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFilingRegistrantRole : Migration
    {
        // EquityIssuer is read by every page, so its lock is taken last and held for one catalog change only.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RegistrantMember",
                table: "IssuerCoverStatement",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RegistrantRole",
                table: "IssuerCoverStatement",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "FilesAsCoRegistrant",
                table: "EquityIssuer",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FilesAsCoRegistrant",
                table: "EquityIssuer");

            migrationBuilder.DropColumn(
                name: "RegistrantMember",
                table: "IssuerCoverStatement");

            migrationBuilder.DropColumn(
                name: "RegistrantRole",
                table: "IssuerCoverStatement");
        }
    }
}
