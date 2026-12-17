using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFilingTextReplacement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Deferral",
                table: "FilingTableLossCheck",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeferralDetail",
                table: "FilingTableLossCheck",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RebuildAttempts",
                table: "FilingTableLossCheck",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "RebuildVersion",
                table: "FilingTableLossCheck",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReplacedAt",
                table: "FilingTableLossCheck",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReplacedContentId",
                table: "FilingTableLossCheck",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReplacedDetectorVersion",
                table: "FilingTableLossCheck",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Deferral",
                table: "FilingTableLossCheck");

            migrationBuilder.DropColumn(
                name: "DeferralDetail",
                table: "FilingTableLossCheck");

            migrationBuilder.DropColumn(
                name: "RebuildAttempts",
                table: "FilingTableLossCheck");

            migrationBuilder.DropColumn(
                name: "RebuildVersion",
                table: "FilingTableLossCheck");

            migrationBuilder.DropColumn(
                name: "ReplacedAt",
                table: "FilingTableLossCheck");

            migrationBuilder.DropColumn(
                name: "ReplacedContentId",
                table: "FilingTableLossCheck");

            migrationBuilder.DropColumn(
                name: "ReplacedDetectorVersion",
                table: "FilingTableLossCheck");
        }
    }
}
