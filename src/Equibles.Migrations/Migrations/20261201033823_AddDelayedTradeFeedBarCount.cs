using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddDelayedTradeFeedBarCount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "BarsOverwroteFeedBar",
                table: "DelayedTradeImportPartition",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Existing partitions carry their count over; new writes fill both columns until the old one is unmapped.
            migrationBuilder.Sql(
                "UPDATE \"DelayedTradeImportPartition\" SET \"BarsOverwroteFeedBar\" = \"BarsOverwroteYahoo\" WHERE \"BarsOverwroteYahoo\" <> 0;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BarsOverwroteFeedBar",
                table: "DelayedTradeImportPartition");
        }
    }
}
