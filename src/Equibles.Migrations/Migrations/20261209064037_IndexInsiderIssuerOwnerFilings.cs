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
            DropInvalidLeftover(migrationBuilder);
            // Concurrent builds wait for older transactions. Let the migration's command timeout
            // bound that wait without changing a session setting that can survive failed DDL.
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{IssuerOwnerFilings}\" ON \"InsiderTransaction\" "
                    + "(\"EquityIssuerId\", \"InsiderOwnerId\", \"TransactionDate\") "
                    + "INCLUDE (\"FilingDate\", \"AccessionNumber\") "
                    + "WHERE \"SecurityKind\" = 1;",
                suppressTransaction: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{IssuerOwnerFilings}\";",
                suppressTransaction: true
            );
        }

        // An interrupted CONCURRENTLY build leaves an invalid index that IF NOT EXISTS would keep.
        // Renaming it aside takes only SHARE UPDATE EXCLUSIVE, where a plain DROP would queue every
        // reader and writer behind an ACCESS EXCLUSIVE lock. A retry may find both names, but
        // only an invalid index left by this migration is eligible for cleanup.
        private static void DropInvalidLeftover(MigrationBuilder migrationBuilder)
        {
            var aside = IssuerOwnerFilings + "_inv";
            migrationBuilder.Sql(
                $$"""
                DO $$ BEGIN
                    IF EXISTS (
                        SELECT FROM pg_stat_progress_create_index
                        WHERE index_relid IN (
                            to_regclass('"{{IssuerOwnerFilings}}"'), to_regclass('"{{aside}}"')
                        )
                    ) THEN
                        RAISE EXCEPTION '{{IssuerOwnerFilings}} is still being built; migrate once the build finishes';
                    END IF;
                    IF to_regclass('"{{aside}}"') IS NOT NULL AND NOT EXISTS (
                        SELECT FROM pg_index
                        WHERE indexrelid = to_regclass('"{{aside}}"')
                            AND indrelid = '"InsiderTransaction"'::regclass
                            AND NOT indisvalid
                    ) THEN
                        RAISE EXCEPTION 'Unexpected relation under the reserved index name {{aside}}';
                    END IF;
                END $$;
                """,
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{aside}\";",
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                $$"""
                DO $$ BEGIN
                    IF EXISTS (
                        SELECT FROM pg_index
                        WHERE indexrelid = to_regclass('"{{IssuerOwnerFilings}}"')
                            AND indrelid = '"InsiderTransaction"'::regclass
                            AND NOT indisvalid
                    ) THEN
                        ALTER INDEX "{{IssuerOwnerFilings}}" RENAME TO "{{aside}}";
                    END IF;
                END $$;
                """,
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{aside}\";",
                suppressTransaction: true
            );
        }
    }
}
