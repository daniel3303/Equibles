using Equibles.Holdings.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Indexes the holder list's 13F common-share rows with every column it reads, and each
    /// quarter's 13F filings, so a large stock's holder list and its cache fingerprint are read
    /// inside the indexes instead of a heap visit per row. Both are built concurrently, setting an
    /// invalid leftover aside first.
    /// </summary>
    public partial class IndexHolderListPositions : Migration
    {
        private const string StockQuarterPositions =
            HoldingsModuleConfiguration.StockQuarterPositionsIndex;
        private const string Quarter13FFilings = HoldingsModuleConfiguration.Quarter13FFilingsIndex;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            DropInvalidLeftover(migrationBuilder, StockQuarterPositions, "InstitutionalHolding");
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{StockQuarterPositions}\" ON \"InstitutionalHolding\" "
                    + "(\"EquityIssuerId\", \"ReportDate\", \"ListedTicker\", \"InstitutionalHolderId\") "
                    + "INCLUDE (\"ShareType\", \"Shares\", \"Value\", \"ValuePending\", \"ValueUnavailable\", "
                    + "\"FilingDate\", \"AccessionNumber\") "
                    + "WHERE \"FilingType\" = 0 AND \"OptionType\" IS NULL;",
                suppressTransaction: true
            );
            DropInvalidLeftover(migrationBuilder, Quarter13FFilings, "InstitutionalFiling");
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{Quarter13FFilings}\" ON \"InstitutionalFiling\" "
                    + "(\"ReportDate\") "
                    + "INCLUDE (\"AccessionNumber\", \"InstitutionalHolderId\", \"IsAmendment\", "
                    + "\"PositionCount\", \"DeclaredTotalValue\") "
                    + "WHERE \"FilingType\" = 0;",
                suppressTransaction: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{Quarter13FFilings}\";",
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{StockQuarterPositions}\";",
                suppressTransaction: true
            );
        }

        // An interrupted CONCURRENTLY build leaves an invalid index that IF NOT EXISTS would keep.
        // Renaming it aside takes only SHARE UPDATE EXCLUSIVE, where a plain DROP would queue every
        // reader and writer of the table behind an ACCESS EXCLUSIVE lock. A build still running
        // under that name is also invalid, so the migration refuses instead of discarding it. The
        // aside name is cut to fit PostgreSQL's 63-character identifier limit.
        private static void DropInvalidLeftover(
            MigrationBuilder migrationBuilder,
            string name,
            string table
        )
        {
            var aside = name[..Math.Min(name.Length, 59)] + "_inv";
            migrationBuilder.Sql(
                "DO $$ BEGIN "
                    + "IF EXISTS (SELECT 1 FROM pg_stat_progress_create_index p "
                    + $"WHERE p.index_relid = to_regclass('\"{name}\"')) THEN "
                    + $"RAISE EXCEPTION '{name} is still being built; migrate once the build finishes'; END IF; "
                    + "IF EXISTS (SELECT 1 FROM pg_index i "
                    + $"WHERE i.indexrelid = to_regclass('\"{name}\"') "
                    + $"AND i.indrelid = to_regclass('\"{table}\"') "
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
