using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddEquiblesMarketCursors : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EquiblesMarketCursor",
                columns: table => new
                {
                    Market = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: false),
                    BarsReadThrough = table.Column<DateOnly>(type: "date", nullable: true),
                    AdjustmentsReadThrough = table.Column<DateOnly>(type: "date", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquiblesMarketCursor", x => x.Market);
                });

            // The US position moves to its cursor row, so an install mirroring the US market keeps its place.
            migrationBuilder.Sql(
                """
                INSERT INTO "EquiblesMarketCursor" ("Market", "BarsReadThrough", "AdjustmentsReadThrough")
                SELECT 'US', "BarsReadThrough", "AdjustmentsReadThrough"
                FROM "EquiblesMarketSync"
                WHERE "BarsReadThrough" IS NOT NULL OR "AdjustmentsReadThrough" IS NOT NULL
                LIMIT 1;
                """);

            migrationBuilder.DropColumn(
                name: "AdjustmentsReadThrough",
                table: "EquiblesMarketSync");

            migrationBuilder.DropColumn(
                name: "BarsReadThrough",
                table: "EquiblesMarketSync");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "AdjustmentsReadThrough",
                table: "EquiblesMarketSync",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "BarsReadThrough",
                table: "EquiblesMarketSync",
                type: "date",
                nullable: true);

            migrationBuilder.Sql(
                """
                UPDATE "EquiblesMarketSync" SET
                    "BarsReadThrough" = (SELECT "BarsReadThrough" FROM "EquiblesMarketCursor" WHERE "Market" = 'US'),
                    "AdjustmentsReadThrough" = (SELECT "AdjustmentsReadThrough" FROM "EquiblesMarketCursor" WHERE "Market" = 'US');
                """);

            migrationBuilder.DropTable(
                name: "EquiblesMarketCursor");
        }
    }
}
