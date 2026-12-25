using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddBackfillStateRound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Failures",
                table: "BackfillState",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Finished",
                table: "BackfillState",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "FinishedAt",
                table: "BackfillState",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Places",
                table: "BackfillState",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RetryAt",
                table: "BackfillState",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RoundId",
                table: "BackfillState",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RunToken",
                table: "BackfillState",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StartedAt",
                table: "BackfillState",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Step",
                table: "BackfillState",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Unfinished",
                table: "BackfillState",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Failures",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "Finished",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "FinishedAt",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "Places",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "RetryAt",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "RoundId",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "RunToken",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "StartedAt",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "Step",
                table: "BackfillState");

            migrationBuilder.DropColumn(
                name: "Unfinished",
                table: "BackfillState");
        }
    }
}
