using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddEquityIssuerSuccession : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EquityIssuerSuccession",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    PredecessorCik = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    SuccessorCik = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Ticker = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    HandoverOn = table.Column<DateOnly>(type: "date", nullable: false),
                    ReleasedCusip = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true),
                    ReleasedIsin = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: true),
                    CreationTime = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EquityIssuerSuccession", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EquityIssuerSuccession_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EquityIssuerSuccession_EquityIssuerId_SuccessorCik",
                table: "EquityIssuerSuccession",
                columns: new[] { "EquityIssuerId", "SuccessorCik" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EquityIssuerSuccession");
        }
    }
}
