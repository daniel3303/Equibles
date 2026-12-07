using Equibles.Holdings.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Indexes holdings by the listed security and its filing date inside an issuer, so the
    /// recent-filing badge of one fund series, or of a trust's own listing, reads that label's
    /// window instead of the recent rows of every sibling series. The label key is collated, so
    /// a read naming a ticker seeks it by label only when it names that collation. Built
    /// concurrently, setting an invalid leftover aside first.
    /// </summary>
    public partial class IndexListingFilingActivity : Migration
    {
        private const string ListingFilingActivity =
            HoldingsModuleConfiguration.ListingFilingActivityIndex;
        private const string LabelCollation =
            HoldingsModuleConfiguration.ListingFilingActivityLabelCollation;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            DropInvalidLeftover(migrationBuilder, ListingFilingActivity);
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{ListingFilingActivity}\" ON \"InstitutionalHolding\" "
                    + $"(\"EquityIssuerId\", \"ListedTicker\" COLLATE \"{LabelCollation}\", \"FilingDate\") "
                    + "INCLUDE (\"AccessionNumber\", \"InstitutionalHolderId\", \"FilingType\");",
                suppressTransaction: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{ListingFilingActivity}\";",
                suppressTransaction: true
            );
        }

        // An interrupted CONCURRENTLY build leaves an invalid index that IF NOT EXISTS would keep.
        // Renaming it aside takes only SHARE UPDATE EXCLUSIVE, where a plain DROP would queue every
        // reader and writer of the table behind an ACCESS EXCLUSIVE lock. A build still running
        // under that name is also invalid, so the migration refuses instead of discarding it. The
        // aside name is cut to fit PostgreSQL's 63-character identifier limit.
        private static void DropInvalidLeftover(MigrationBuilder migrationBuilder, string name)
        {
            var aside = name[..Math.Min(name.Length, 59)] + "_inv";
            migrationBuilder.Sql(
                "DO $$ BEGIN "
                    + "IF EXISTS (SELECT 1 FROM pg_stat_progress_create_index p "
                    + $"WHERE p.index_relid = to_regclass('\"{name}\"')) THEN "
                    + $"RAISE EXCEPTION '{name} is still being built; migrate once the build finishes'; END IF; "
                    + "IF EXISTS (SELECT 1 FROM pg_index i "
                    + $"WHERE i.indexrelid = to_regclass('\"{name}\"') "
                    + "AND i.indrelid = to_regclass('\"InstitutionalHolding\"') "
                    + "AND NOT i.indisvalid) THEN "
                    + $"EXECUTE 'ALTER INDEX \"{name}\" RENAME TO \"{aside}\"'; END IF; END $$;",
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{aside}\";",
                suppressTransaction: true
            );
        }
    }
}
