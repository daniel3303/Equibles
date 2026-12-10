using Equibles.InsiderTrading.Data;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Indexes each insider's actual-share filings at an issuer with their accession and dates, so
    /// the holder list's insider lane reads an issuer's whole history inside the index instead of a
    /// heap visit per row. Built concurrently, setting an invalid leftover aside first.
    /// </summary>
    public partial class IndexInsiderIssuerOwnerFilings : Migration
    {
        private const string IssuerOwnerFilings =
            InsiderTradingModuleConfiguration.IssuerOwnerFilingsIndex;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET lock_timeout = '5s';", suppressTransaction: true);
            DropInvalidLeftover(migrationBuilder, IssuerOwnerFilings, "InsiderTransaction");
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{IssuerOwnerFilings}\" ON \"InsiderTransaction\" "
                    + "(\"EquityIssuerId\", \"InsiderOwnerId\", \"TransactionDate\") "
                    + "INCLUDE (\"FilingDate\", \"AccessionNumber\") "
                    + "WHERE \"SecurityKind\" = 1;",
                suppressTransaction: true
            );
            migrationBuilder.Sql("RESET lock_timeout;", suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET lock_timeout = '5s';", suppressTransaction: true);
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{IssuerOwnerFilings}\";",
                suppressTransaction: true
            );
            migrationBuilder.Sql("RESET lock_timeout;", suppressTransaction: true);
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
