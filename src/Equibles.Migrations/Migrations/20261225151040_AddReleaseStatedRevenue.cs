using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddReleaseStatedRevenue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReleaseStatedRevenue",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    TextsFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Quarter = table.Column<decimal>(type: "numeric", nullable: true),
                    Year = table.Column<decimal>(type: "numeric", nullable: true),
                    QuarterRounding = table.Column<decimal>(type: "numeric", nullable: false),
                    YearRounding = table.Column<decimal>(type: "numeric", nullable: false),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceLine = table.Column<int>(type: "integer", nullable: false),
                    SourceRow = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    CreationTime = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReleaseStatedRevenue", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReleaseStatedRevenue_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RestatedRevenueCheck",
                columns: table => new
                {
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: false),
                    CheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RestatedRevenueCheck", x => x.EquityIssuerId);
                    table.ForeignKey(
                        name: "FK_RestatedRevenueCheck_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReleaseStatedRevenue_EquityIssuerId_PeriodEnd",
                table: "ReleaseStatedRevenue",
                columns: new[] { "EquityIssuerId", "PeriodEnd" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReleaseStatedRevenue");

            migrationBuilder.DropTable(
                name: "RestatedRevenueCheck");
        }
    }
}
