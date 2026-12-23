using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Adds <c>InsiderTransaction.RepeatOfAccessionNumber</c>, which marks a trade an earlier filing by
    /// the same reporting owner already reported, and carries it in both covering indexes so trade
    /// sums that now drop repeated reports keep their index-only scans. Each index is built
    /// concurrently under a temporary name, swapped in and renamed, so reads never lose it; every
    /// step is idempotent, so a retry after a failure part-way resumes where it stopped.
    /// </summary>
    public partial class MarkRepeatedInsiderReports : Migration
    {
        private const string IssuerDateIndex = "IX_InsiderTransaction_EquityIssuerId_TransactionDate_Covering";
        private const string IssuerDateBuild = "IX_InsiderTransaction_IssuerDate_CoveringBuild";
        private const string DateIndex = "IX_InsiderTransaction_TransactionDate_Covering";
        private const string DateBuild = "IX_InsiderTransaction_Date_CoveringBuild";

        private const string IssuerDateKeys = "\"EquityIssuerId\", \"TransactionDate\"";
        private const string DateKeys = "\"TransactionDate\"";

        private const string IssuerDateIncludes =
            "\"FilingDate\", \"TransactionCode\", \"Shares\", \"PricePerShare\", \"InsiderOwnerId\", "
            + "\"IsRule10b5One\", \"IsPriceValid\", \"SecurityKind\", \"SecurityTitle\"";
        private const string DateIncludes =
            "\"Shares\", \"PricePerShare\", \"IsPriceValid\", \"SecurityKind\", \"SecurityTitle\", "
            + "\"EquityIssuerId\", \"InsiderOwnerId\", \"TransactionCode\", \"IsRule10b5One\"";
        private const string RepeatColumn = ", \"RepeatOfAccessionNumber\"";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE \"InsiderTransaction\" "
                    + "ADD COLUMN IF NOT EXISTS \"RepeatOfAccessionNumber\" character varying(32);"
            );
            Rebuild(migrationBuilder, IssuerDateIndex, IssuerDateBuild, IssuerDateKeys, IssuerDateIncludes + RepeatColumn);
            Rebuild(migrationBuilder, DateIndex, DateBuild, DateKeys, DateIncludes + RepeatColumn);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            Rebuild(migrationBuilder, IssuerDateIndex, IssuerDateBuild, IssuerDateKeys, IssuerDateIncludes);
            Rebuild(migrationBuilder, DateIndex, DateBuild, DateKeys, DateIncludes);
            migrationBuilder.Sql(
                "ALTER TABLE \"InsiderTransaction\" DROP COLUMN IF EXISTS \"RepeatOfAccessionNumber\";"
            );
        }

        // Builds the new shape beside the live index, then swaps it in under the live name.
        private static void Rebuild(
            MigrationBuilder migrationBuilder,
            string indexName,
            string buildName,
            string keys,
            string includes
        )
        {
            DropInvalidLeftover(migrationBuilder, buildName);
            migrationBuilder.Sql(
                $"CREATE INDEX CONCURRENTLY IF NOT EXISTS \"{buildName}\" ON \"InsiderTransaction\" ({keys}) INCLUDE ({includes});",
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{indexName}\";",
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                $"ALTER INDEX IF EXISTS \"{buildName}\" RENAME TO \"{indexName}\";",
                suppressTransaction: true
            );
        }

        // An interrupted CONCURRENTLY build leaves an invalid index that IF NOT EXISTS would keep.
        // Renaming it aside takes only SHARE UPDATE EXCLUSIVE, where a plain DROP would queue every
        // reader and writer of the table behind an ACCESS EXCLUSIVE lock. A build still running
        // under that name is also invalid, so the migration refuses instead of discarding it.
        private static void DropInvalidLeftover(MigrationBuilder migrationBuilder, string name)
        {
            var aside = name[..Math.Min(name.Length, 59)] + "_inv";
            migrationBuilder.Sql(
                "DO $$ BEGIN "
                    + "IF EXISTS (SELECT 1 FROM pg_stat_progress_create_index p "
                    + $"JOIN pg_class c ON c.oid = p.index_relid WHERE c.relname = '{name}') THEN "
                    + $"RAISE EXCEPTION '{name} is still being built; migrate once the build finishes'; END IF; "
                    + "IF EXISTS (SELECT 1 FROM pg_class c JOIN pg_index i ON i.indexrelid = c.oid "
                    + $"WHERE c.relname = '{name}' AND NOT i.indisvalid) THEN "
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
