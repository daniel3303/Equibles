using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddReleaseStatedQuarter : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReleaseStatedQuarter",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ReleaseStatementReadId = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    FiledDate = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    BasicEps = table.Column<decimal>(type: "numeric", nullable: false),
                    DilutedEps = table.Column<decimal>(type: "numeric", nullable: true),
                    YearBasicEps = table.Column<decimal>(type: "numeric", nullable: false),
                    YearDilutedEps = table.Column<decimal>(type: "numeric", nullable: true),
                    Income = table.Column<decimal>(type: "numeric", nullable: false),
                    YearIncome = table.Column<decimal>(type: "numeric", nullable: false),
                    SourceLine = table.Column<int>(type: "integer", nullable: false),
                    SourceRow = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReleaseStatedQuarter", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReleaseStatedQuarter_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ReleaseStatedQuarter_ReleaseStatementRead_ReleaseStatementR~",
                        column: x => x.ReleaseStatementReadId,
                        principalTable: "ReleaseStatementRead",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReleaseStatedQuarter_EquityIssuerId_PeriodEnd",
                table: "ReleaseStatedQuarter",
                columns: new[] { "EquityIssuerId", "PeriodEnd" });

            migrationBuilder.CreateIndex(
                name: "IX_ReleaseStatedQuarter_ReleaseStatementReadId",
                table: "ReleaseStatedQuarter",
                column: "ReleaseStatementReadId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReleaseStatedQuarter");
        }
    }
}
