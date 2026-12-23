using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddHoldingsRescanFilings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<List<Guid>>(
                name: "AffectedIssuerIds",
                table: "HoldingsCusipRescan",
                type: "uuid[]",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "HoldingsRescanFiling",
                columns: table => new
                {
                    RescanId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HoldingsRescanFiling", x => new { x.RescanId, x.AccessionNumber });
                });

            migrationBuilder.CreateIndex(
                name: "IX_HoldingsRescanFiling_AccessionNumber",
                table: "HoldingsRescanFiling",
                column: "AccessionNumber");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "HoldingsRescanFiling");

            migrationBuilder.DropColumn(
                name: "AffectedIssuerIds",
                table: "HoldingsCusipRescan");
        }
    }
}
