using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddBackfillStateStepProgress : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Failures",
                table: "BackfillState",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "FinishedAt",
                table: "BackfillState",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InputVersion",
                table: "BackfillState",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Place",
                table: "BackfillState",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RetryAt",
                table: "BackfillState",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StartedAt",
                table: "BackfillState",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Failures",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "FinishedAt",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "InputVersion",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "Place",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "RetryAt",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "StartedAt",
                table: "BackfillState");
        }
    }
}
