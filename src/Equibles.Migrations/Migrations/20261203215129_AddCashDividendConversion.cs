using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddCashDividendConversion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ConversionRate",
                table: "CashDividend",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "ConversionRateDate",
                table: "CashDividend",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ConvertedFromAmountPerShare",
                table: "CashDividend",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConvertedFromCurrency",
                table: "CashDividend",
                type: "character varying(3)",
                maxLength: 3,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ConversionRate",
                table: "CashDividend");

            migrationBuilder.DropColumn(
                name: "ConversionRateDate",
                table: "CashDividend");

            migrationBuilder.DropColumn(
                name: "ConvertedFromAmountPerShare",
                table: "CashDividend");

            migrationBuilder.DropColumn(
                name: "ConvertedFromCurrency",
                table: "CashDividend");
        }
    }
}
