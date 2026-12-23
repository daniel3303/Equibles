using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddInsiderTradingPlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TradingPlansAttempts",
                table: "Document",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TradingPlansVersion",
                table: "Document",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "InsiderTradingPlan",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    FilingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    InsiderName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    InsiderTitle = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Action = table.Column<int>(type: "integer", nullable: false),
                    IsRule10b5One = table.Column<bool>(type: "boolean", nullable: false),
                    AdoptionDate = table.Column<DateOnly>(type: "date", nullable: true),
                    TerminationDate = table.Column<DateOnly>(type: "date", nullable: true),
                    ExpirationDate = table.Column<DateOnly>(type: "date", nullable: true),
                    DurationDays = table.Column<int>(type: "integer", nullable: true),
                    Shares = table.Column<decimal>(type: "numeric", nullable: true),
                    Terms = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    CreationTime = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InsiderTradingPlan", x => x.Id);
                    table.ForeignKey(
                        name: "FK_InsiderTradingPlan_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InsiderTradingPlan_EquityIssuerId_FilingDate",
                table: "InsiderTradingPlan",
                columns: new[] { "EquityIssuerId", "FilingDate" });

            migrationBuilder.CreateIndex(
                name: "IX_InsiderTradingPlan_EquityIssuerId_PeriodEnd",
                table: "InsiderTradingPlan",
                columns: new[] { "EquityIssuerId", "PeriodEnd" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InsiderTradingPlan");

            migrationBuilder.DropColumn(
                name: "TradingPlansAttempts",
                table: "Document");

            migrationBuilder.DropColumn(
                name: "TradingPlansVersion",
                table: "Document");
        }
    }
}
