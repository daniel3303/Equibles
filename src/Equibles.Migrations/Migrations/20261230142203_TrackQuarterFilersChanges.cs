using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Installs per-quarter statement triggers on InstitutionalFiling under a distinct
    /// QuarterFilersChange_ prefix so older binaries checking HolderListChange_ (20 triggers) keep
    /// their exact count and the legacy global institutional_filings trigger stays untouched.
    /// </summary>
    public partial class TrackQuarterFilersChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                SET LOCAL lock_timeout = '5s';

                -- Npgsql stores DateOnly bounds as PostgreSQL infinities. Match the reader's keys.
                -- ReportDate is NOT NULL, so let Postgres inline this CASE into each trigger query.
                CREATE OR REPLACE FUNCTION "QuarterFilersChange_ReportDate"(report_date date)
                RETURNS text LANGUAGE sql STABLE AS $$
                    SELECT CASE report_date
                        WHEN DATE 'infinity' THEN '9999-12-31'
                        WHEN DATE '-infinity' THEN '0001-01-01'
                        ELSE to_char(report_date, 'YYYY-MM-DD')
                    END;
                $$;

                CREATE OR REPLACE FUNCTION "QuarterFilersChange_FilingRows"() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    -- One row per touched quarter per statement; a no-op UPDATE moves nothing.
                    IF TG_OP = 'INSERT' THEN
                        INSERT INTO "HolderListChange" ("Key", "Weight")
                        SELECT DISTINCT 'institutional_filings:' || "QuarterFilersChange_ReportDate"(n."ReportDate"), 1
                        FROM new_rows AS n;
                    ELSIF TG_OP = 'UPDATE' THEN
                        INSERT INTO "HolderListChange" ("Key", "Weight")
                        SELECT DISTINCT 'institutional_filings:' || "QuarterFilersChange_ReportDate"(touched.report_date), 1
                        FROM old_rows AS o
                        FULL JOIN new_rows AS n ON n."Id" = o."Id"
                        CROSS JOIN LATERAL (VALUES (o."ReportDate"), (n."ReportDate")) AS touched(report_date)
                        WHERE o IS DISTINCT FROM n AND touched.report_date IS NOT NULL;
                    ELSE
                        INSERT INTO "HolderListChange" ("Key", "Weight")
                        SELECT DISTINCT 'institutional_filings:' || "QuarterFilersChange_ReportDate"(o."ReportDate"), 1
                        FROM old_rows AS o;
                    END IF;
                    RETURN NULL;
                END
                $$;

                CREATE OR REPLACE FUNCTION "QuarterFilersChange_Truncate"() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    INSERT INTO "HolderListChange" ("Key", "Weight")
                    VALUES ('institutional_filings:truncated', 1);
                    RETURN NULL;
                END
                $$;

                DROP TRIGGER IF EXISTS "QuarterFilersChange_InstitutionalFilingInsert" ON "InstitutionalFiling";
                CREATE TRIGGER "QuarterFilersChange_InstitutionalFilingInsert"
                    AFTER INSERT ON "InstitutionalFiling" REFERENCING NEW TABLE AS new_rows
                    FOR EACH STATEMENT EXECUTE FUNCTION "QuarterFilersChange_FilingRows"();
                ALTER TABLE "InstitutionalFiling" ENABLE ALWAYS TRIGGER "QuarterFilersChange_InstitutionalFilingInsert";

                DROP TRIGGER IF EXISTS "QuarterFilersChange_InstitutionalFilingUpdate" ON "InstitutionalFiling";
                CREATE TRIGGER "QuarterFilersChange_InstitutionalFilingUpdate"
                    AFTER UPDATE ON "InstitutionalFiling" REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
                    FOR EACH STATEMENT EXECUTE FUNCTION "QuarterFilersChange_FilingRows"();
                ALTER TABLE "InstitutionalFiling" ENABLE ALWAYS TRIGGER "QuarterFilersChange_InstitutionalFilingUpdate";

                DROP TRIGGER IF EXISTS "QuarterFilersChange_InstitutionalFilingDelete" ON "InstitutionalFiling";
                CREATE TRIGGER "QuarterFilersChange_InstitutionalFilingDelete"
                    AFTER DELETE ON "InstitutionalFiling" REFERENCING OLD TABLE AS old_rows
                    FOR EACH STATEMENT EXECUTE FUNCTION "QuarterFilersChange_FilingRows"();
                ALTER TABLE "InstitutionalFiling" ENABLE ALWAYS TRIGGER "QuarterFilersChange_InstitutionalFilingDelete";

                DROP TRIGGER IF EXISTS "QuarterFilersChange_InstitutionalFilingTruncate" ON "InstitutionalFiling";
                CREATE TRIGGER "QuarterFilersChange_InstitutionalFilingTruncate"
                    AFTER TRUNCATE ON "InstitutionalFiling"
                    FOR EACH STATEMENT EXECUTE FUNCTION "QuarterFilersChange_Truncate"();
                ALTER TABLE "InstitutionalFiling" ENABLE ALWAYS TRIGGER "QuarterFilersChange_InstitutionalFilingTruncate";
                """
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                SET LOCAL lock_timeout = '5s';
                DROP TRIGGER IF EXISTS "QuarterFilersChange_InstitutionalFilingInsert" ON "InstitutionalFiling";
                DROP TRIGGER IF EXISTS "QuarterFilersChange_InstitutionalFilingUpdate" ON "InstitutionalFiling";
                DROP TRIGGER IF EXISTS "QuarterFilersChange_InstitutionalFilingDelete" ON "InstitutionalFiling";
                DROP TRIGGER IF EXISTS "QuarterFilersChange_InstitutionalFilingTruncate" ON "InstitutionalFiling";
                DROP FUNCTION IF EXISTS "QuarterFilersChange_FilingRows"();
                DROP FUNCTION IF EXISTS "QuarterFilersChange_Truncate"();
                DROP FUNCTION IF EXISTS "QuarterFilersChange_ReportDate"(date);
                DELETE FROM "HolderListChange" WHERE "Key" LIKE 'institutional_filings:%';
                """
            );
        }
    }
}
