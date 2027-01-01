using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFinraListingCoverageAndPartitionFirstImportedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "FirstImportedAt",
                table: "FinraImportPartition",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "FinraListingCoverage",
                columns: table => new
                {
                    Dataset = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EquityListingId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceTicker = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    OwedFrom = table.Column<DateOnly>(type: "date", nullable: true),
                    OwedThrough = table.Column<DateOnly>(type: "date", nullable: true),
                    OwedSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AbsentSince = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastConflictDate = table.Column<DateOnly>(type: "date", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FinraListingCoverage", x => new { x.Dataset, x.EquityListingId, x.SourceTicker });
                    table.ForeignKey(
                        name: "FK_FinraListingCoverage_EquityListing_EquityListingId",
                        column: x => x.EquityListingId,
                        principalTable: "EquityListing",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FinraListingCoverage_Dataset_OwedSince",
                table: "FinraListingCoverage",
                columns: new[] { "Dataset", "OwedSince" });

            migrationBuilder.CreateIndex(
                name: "IX_FinraListingCoverage_EquityListingId",
                table: "FinraListingCoverage",
                column: "EquityListingId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FinraListingCoverage");

            migrationBuilder.DropColumn(
                name: "FirstImportedAt",
                table: "FinraImportPartition");
        }
    }
}
