using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    public partial class IndexLegacyCombinedStatementEvidence : Migration
    {
        private const string IndexName = "IX_ReportedFinancialStatement_LegacyEntityHeading";
        private const string InvalidIndexName = IndexName + "_inv";
        private const string IndexPredicate =
            "\"OwnershipKey\" IS NULL AND \"Payload\" @? 'strict $ ? (@.type() == \"object\" && exists(@.Rows) && @.Rows.type() == \"array\").Rows[*] ? (@.type() == \"object\" && exists(@.PresentationContext)).PresentationContext ? (@.type() == \"string\" && @ starts with \"defref_dei_LegalEntityAxis=\")'::jsonpath";

        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A cancelled concurrent build leaves an invalid index that IF NOT EXISTS would keep.
            // Set it aside under the lighter ALTER INDEX lock, then drop it concurrently.
            migrationBuilder.Sql(
                $"""
                DO $$ BEGIN
                    IF EXISTS (
                        SELECT 1 FROM pg_stat_progress_create_index
                        WHERE index_relid = to_regclass('"{IndexName}"')
                    ) THEN
                        RAISE EXCEPTION '{IndexName} is still being built';
                    END IF;
                    IF EXISTS (
                        SELECT 1 FROM pg_index
                        WHERE indexrelid = to_regclass('"{IndexName}"')
                            AND indrelid = to_regclass('"ReportedFinancialStatement"')
                            AND NOT indisvalid
                    ) THEN
                        ALTER INDEX "{IndexName}" RENAME TO "{InvalidIndexName}";
                    END IF;
                END $$;
                """,
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{InvalidIndexName}\";",
                suppressTransaction: true
            );
            migrationBuilder.Sql(
                $"""
                CREATE INDEX CONCURRENTLY IF NOT EXISTS "{IndexName}"
                ON "ReportedFinancialStatement" ("DocumentId")
                WHERE {IndexPredicate};
                """,
                suppressTransaction: true
            );
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"DROP INDEX CONCURRENTLY IF EXISTS \"{IndexName}\";",
                suppressTransaction: true
            );
        }
    }
}
