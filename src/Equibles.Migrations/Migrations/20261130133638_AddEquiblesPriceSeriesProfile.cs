using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddEquiblesPriceSeriesProfile : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "MarketCapShareBase",
                table: "EquiblesPriceSeries",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProfileCheckedAt",
                table: "EquiblesPriceSeries",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MarketCapShareBase",
                table: "EquiblesPriceSeries");

            migrationBuilder.DropColumn(
                name: "ProfileCheckedAt",
                table: "EquiblesPriceSeries");
        }
    }
}
