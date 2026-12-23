using Equibles.Sec.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Indexes a security's share lines across fund reports with the columns the fund lane of the
    /// holder list selects, so finding the funds that hold a stock no longer visits the heap once
    /// per line on record. Built concurrently, setting an invalid leftover aside first.
    /// </summary>
    public partial class IndexFundShareLinesByCusip : Migration
    {
        private const string ShareLinesByCusip = SecModuleConfiguration.ShareLinesByCusipIndex;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            DropInvalidLeftover(migrationBuilder, ShareLinesByCusip);
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{ShareLinesByCusip}\" ON \"NportHolding\" "
                    + "(\"Cusip\", \"NportFilingId\") "
                    + "INCLUDE (\"PayoffProfile\", \"Balance\", \"ValueUsd\", \"PercentValue\") "
                    + "WHERE \"Units\" = 'NS' AND \"Cusip\" IS NOT NULL;",
                suppressTransaction: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{ShareLinesByCusip}\";",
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
