using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class UnmapListingFeedStamps : Migration
    {
        // The model no longer maps the two chart-feed attempt stamps on EquityListing, but the release
        // still running when this migrates does, and EF selects every mapped column when it loads a
        // listing. Dropping them here would break those containers until the rollout retires them, so
        // this migration only moves the model snapshot; the columns are nullable, and a later release
        // drops them with raw SQL.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) { }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) { }
    }
}
