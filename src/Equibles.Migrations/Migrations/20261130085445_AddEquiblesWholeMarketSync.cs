using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddEquiblesWholeMarketSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "RestatedAt",
                table: "EquiblesPriceSeries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "EquiblesMarketSync",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    BarsReadThrough = table.Column<DateOnly>(type: "date", nullable: true),
                    AdjustmentsReadThrough = table.Column<DateOnly>(type: "date", nullable: true),
                    BudgetDay = table.Column<DateOnly>(type: "date", nullable: true),
                    RequestsSpent = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquiblesMarketSync", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EquiblesMarketSync");

            migrationBuilder.DropColumn(
                name: "RestatedAt",
                table: "EquiblesPriceSeries");
        }
    }
}
