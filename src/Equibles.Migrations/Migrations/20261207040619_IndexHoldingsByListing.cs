using Equibles.Holdings.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Indexes holdings by the listed security inside an issuer, and an issuer's Schedule 13D and
    /// 13G rows on their own, so reading one fund series of a trust, or an issuer's beneficial
    /// owners, no longer walks every series' rows or every such filing on record. Both are built
    /// concurrently, setting an invalid leftover aside first.
    /// </summary>
    public partial class IndexHoldingsByListing : Migration
    {
        private const string ListingQuarter = HoldingsModuleConfiguration.ListingQuarterIndex;
        private const string Schedule13DGByIssuer =
            HoldingsModuleConfiguration.Schedule13DGByIssuerIndex;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            DropInvalidLeftover(migrationBuilder, ListingQuarter);
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{ListingQuarter}\" ON \"InstitutionalHolding\" "
                    + "(\"EquityIssuerId\", \"ListedTicker\", \"FilingType\", \"ReportDate\");",
                suppressTransaction: true
            );
            DropInvalidLeftover(migrationBuilder, Schedule13DGByIssuer);
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{Schedule13DGByIssuer}\" ON \"InstitutionalHolding\" "
                    + "(\"EquityIssuerId\", \"ListedTicker\") "
                    + "INCLUDE (\"InstitutionalHolderId\", \"FilingType\", \"ReportDate\", \"FilingDate\", "
                    + "\"AccessionNumber\", \"IsAmendment\", \"Shares\", \"PercentOfClass\", \"Id\") "
                    + "WHERE \"FilingType\" IN (1, 2);",
                suppressTransaction: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{Schedule13DGByIssuer}\";",
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{ListingQuarter}\";",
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
