using Equibles.Sec.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Indexes a foreign security's NPORT positions by (Isin, NportFilingId) with the columns
    /// fund-owner surfaces project, so current-report lookups seek each series' latest filing in
    /// the index instead of heap-filtering every historical line on record. Built concurrently,
    /// setting an invalid leftover aside first. Leaves IX_NportHolding_IsinFiling intact for
    /// expand/contract; a follow-up contract migration drops it concurrently once this index is
    /// live.
    /// </summary>
    public partial class IndexNportPositionsByIsin : Migration
    {
        private const string PositionsByIsin = SecModuleConfiguration.PositionsByIsinIndex;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            DropInvalidLeftover(migrationBuilder, PositionsByIsin);
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{PositionsByIsin}\" ON \"NportHolding\" "
                    + "(\"Isin\", \"NportFilingId\") "
                    + "INCLUDE (\"Id\", \"Balance\", \"Units\", \"ValueUsd\", \"PercentValue\", \"PayoffProfile\") "
                    + "WHERE \"Isin\" IS NOT NULL;",
                suppressTransaction: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{PositionsByIsin}\";",
                suppressTransaction: true
            );
        }

        // An interrupted CONCURRENTLY build leaves an invalid index that IF NOT EXISTS would keep.
        // Renaming it aside takes only SHARE UPDATE EXCLUSIVE, where a plain DROP would queue every
        // reader and writer of the table behind an ACCESS EXCLUSIVE lock. A build still running
        // under that name is also invalid, so the migration refuses instead of discarding it. Any
        // leftover aside index from an earlier interrupted retry is dropped concurrently first. The
        // aside name is cut to fit PostgreSQL's 63-character identifier limit.
        private static void DropInvalidLeftover(MigrationBuilder migrationBuilder, string name)
        {
            var aside = name[..Math.Min(name.Length, 59)] + "_inv";
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{aside}\";",
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                "DO $$ BEGIN "
                    + "IF EXISTS (SELECT 1 FROM pg_stat_progress_create_index p "
                    + $"WHERE p.index_relid = to_regclass('\"{name}\"')) THEN "
                    + $"RAISE EXCEPTION '{name} is still being built; migrate once the build finishes'; END IF; "
                    + "IF EXISTS (SELECT 1 FROM pg_index i "
                    + $"WHERE i.indexrelid = to_regclass('\"{name}\"') "
                    + "AND i.indrelid = to_regclass('\"NportHolding\"') "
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
