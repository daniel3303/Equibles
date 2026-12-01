using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class StoreChartFeedSource : Migration
    {
        // The model no longer maps BarsOverwroteYahoo, but the release still running when this migrates writes it, so
        // the column stays until a later release drops it; a default lets this release insert partitions without it.
        // That release also wrote only the old counter on partitions it settled before reading the new one, so the new
        // counter takes the old one's value wherever they differ. Stored chart-feed sources move to their new name; a row
        // the old release stores under the legacy name during the rollout still reads as the chart feed.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE \"DelayedTradeImportPartition\" ALTER COLUMN \"BarsOverwroteYahoo\" SET DEFAULT 0;");
            migrationBuilder.Sql(
                "UPDATE \"DelayedTradeImportPartition\" SET \"BarsOverwroteFeedBar\" = \"BarsOverwroteYahoo\" WHERE \"BarsOverwroteFeedBar\" <> \"BarsOverwroteYahoo\";");
            migrationBuilder.Sql(
                "UPDATE \"CashDividend\" SET \"Source\" = 'ChartFeed' WHERE \"Source\" = 'Yahoo';");
            migrationBuilder.Sql(
                "UPDATE \"StockSplit\" SET \"Source\" = 'ChartFeed' WHERE \"Source\" = 'Yahoo';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "UPDATE \"StockSplit\" SET \"Source\" = 'Yahoo' WHERE \"Source\" = 'ChartFeed';");
            migrationBuilder.Sql(
                "UPDATE \"CashDividend\" SET \"Source\" = 'Yahoo' WHERE \"Source\" = 'ChartFeed';");
            migrationBuilder.Sql(
                "UPDATE \"DelayedTradeImportPartition\" SET \"BarsOverwroteYahoo\" = \"BarsOverwroteFeedBar\" WHERE \"BarsOverwroteYahoo\" <> \"BarsOverwroteFeedBar\";");
            migrationBuilder.Sql(
                "ALTER TABLE \"DelayedTradeImportPartition\" ALTER COLUMN \"BarsOverwroteYahoo\" DROP DEFAULT;");
        }
    }
}
