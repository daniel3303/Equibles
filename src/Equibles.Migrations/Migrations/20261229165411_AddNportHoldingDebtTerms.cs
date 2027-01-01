using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddNportHoldingDebtTerms : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "DebtAnnualizedRate",
                table: "NportHolding",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DebtCouponKind",
                table: "NportHolding",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DebtInDefault",
                table: "NportHolding",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DebtInterestInArrears",
                table: "NportHolding",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DebtInterestPaidInKind",
                table: "NportHolding",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "DebtMaturityDate",
                table: "NportHolding",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DebtSectionStated",
                table: "NportHolding",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DebtAnnualizedRate",
                table: "NportHolding");

            migrationBuilder.DropColumn(
                name: "DebtCouponKind",
                table: "NportHolding");

            migrationBuilder.DropColumn(
                name: "DebtInDefault",
                table: "NportHolding");

            migrationBuilder.DropColumn(
                name: "DebtInterestInArrears",
                table: "NportHolding");

            migrationBuilder.DropColumn(
                name: "DebtInterestPaidInKind",
                table: "NportHolding");

            migrationBuilder.DropColumn(
                name: "DebtMaturityDate",
                table: "NportHolding");

            migrationBuilder.DropColumn(
                name: "DebtSectionStated",
                table: "NportHolding");
        }
    }
}
