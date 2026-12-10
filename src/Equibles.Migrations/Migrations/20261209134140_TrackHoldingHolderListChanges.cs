using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Moves the holder list change keys of 13F positions on every committed write to them:
    /// statement triggers with transition tables on InstitutionalHolding move the issuer's key and
    /// the stored label's key of every report date whose 13F common-share rows the statement
    /// inserted, deleted or changed in a column the list reads, and TRUNCATE moves the table-wide
    /// key. The key column widens to hold a label after the issuer and date, which needs no
    /// rewrite. The triggers' lock is taken first and waits at most 5 s: queued behind a long
    /// import, it would hold every write of the table behind it.
    /// </summary>
    public partial class TrackHoldingHolderListChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                SET LOCAL lock_timeout = '5s';

                -- Npgsql stores DateOnly bounds as PostgreSQL infinities. Match the reader's keys.
                -- ReportDate is NOT NULL, so let Postgres inline this CASE into each trigger query.
                CREATE OR REPLACE FUNCTION "HolderListChange_HoldingReportDate"(report_date date)
                RETURNS text LANGUAGE sql STABLE AS $$
                    SELECT CASE report_date
                        WHEN DATE 'infinity' THEN '9999-12-31'
                        WHEN DATE '-infinity' THEN '0001-01-01'
                        ELSE to_char(report_date, 'YYYY-MM-DD')
                    END;
                $$;

                CREATE OR REPLACE FUNCTION "HolderListChange_HoldingRows"() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    -- One row per key per statement, for the 13F common-share rows the holder list
                    -- reads; a row an UPDATE left as it was in every column the list reads (a
                    -- re-import, a value retry's counters) moves nothing.
                    IF TG_OP = 'INSERT' THEN
                        INSERT INTO "HolderListChange" ("Key", "Weight")
                        SELECT DISTINCT keyed.key, 1
                        FROM new_rows AS n
                        CROSS JOIN LATERAL (VALUES
                            ('holdings:' || n."EquityIssuerId" || ':' || "HolderListChange_HoldingReportDate"(n."ReportDate")),
                            ('holdings:' || n."EquityIssuerId" || ':' || "HolderListChange_HoldingReportDate"(n."ReportDate")
                                || ':' || COALESCE(n."ListedTicker", ''))
                        ) AS keyed(key)
                        WHERE n."FilingType" = 0 AND n."ShareType" = 0 AND n."OptionType" IS NULL;
                    ELSIF TG_OP = 'UPDATE' THEN
                        INSERT INTO "HolderListChange" ("Key", "Weight")
                        SELECT DISTINCT keyed.key, 1
                        FROM old_rows AS o
                        FULL JOIN new_rows AS n ON n."Id" = o."Id"
                        CROSS JOIN LATERAL (VALUES
                            (o."EquityIssuerId", o."ReportDate", o."ListedTicker",
                                o."FilingType" = 0 AND o."ShareType" = 0 AND o."OptionType" IS NULL),
                            (n."EquityIssuerId", n."ReportDate", n."ListedTicker",
                                n."FilingType" = 0 AND n."ShareType" = 0 AND n."OptionType" IS NULL)
                        ) AS touched(issuer, report_date, label, listed)
                        CROSS JOIN LATERAL (VALUES
                            ('holdings:' || touched.issuer || ':' || "HolderListChange_HoldingReportDate"(touched.report_date)),
                            ('holdings:' || touched.issuer || ':' || "HolderListChange_HoldingReportDate"(touched.report_date)
                                || ':' || COALESCE(touched.label, ''))
                        ) AS keyed(key)
                        WHERE touched.listed
                            AND (o."InstitutionalHolderId", o."EquityIssuerId", o."ReportDate", o."ListedTicker",
                                o."Shares", o."Value", o."ValuePending", o."ValueUnavailable", o."FilingDate",
                                o."AccessionNumber", o."FilingType", o."ShareType", o."OptionType")
                            IS DISTINCT FROM (n."InstitutionalHolderId", n."EquityIssuerId", n."ReportDate",
                                n."ListedTicker", n."Shares", n."Value", n."ValuePending", n."ValueUnavailable",
                                n."FilingDate", n."AccessionNumber", n."FilingType", n."ShareType", n."OptionType");
                    ELSE
                        INSERT INTO "HolderListChange" ("Key", "Weight")
                        SELECT DISTINCT keyed.key, 1
                        FROM old_rows AS o
                        CROSS JOIN LATERAL (VALUES
                            ('holdings:' || o."EquityIssuerId" || ':' || "HolderListChange_HoldingReportDate"(o."ReportDate")),
                            ('holdings:' || o."EquityIssuerId" || ':' || "HolderListChange_HoldingReportDate"(o."ReportDate")
                                || ':' || COALESCE(o."ListedTicker", ''))
                        ) AS keyed(key)
                        WHERE o."FilingType" = 0 AND o."ShareType" = 0 AND o."OptionType" IS NULL;
                    END IF;
                    RETURN NULL;
                END
                $$;

                CREATE TRIGGER "HolderListChange_InstitutionalHoldingInsert"
                    AFTER INSERT ON "InstitutionalHolding" REFERENCING NEW TABLE AS new_rows
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_HoldingRows"();
                CREATE TRIGGER "HolderListChange_InstitutionalHoldingUpdate"
                    AFTER UPDATE ON "InstitutionalHolding" REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_HoldingRows"();
                CREATE TRIGGER "HolderListChange_InstitutionalHoldingDelete"
                    AFTER DELETE ON "InstitutionalHolding" REFERENCING OLD TABLE AS old_rows
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_HoldingRows"();
                CREATE TRIGGER "HolderListChange_InstitutionalHoldingTruncate"
                    AFTER TRUNCATE ON "InstitutionalHolding"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('holdings');
                """
            );
            migrationBuilder.AlterColumn<string>(
                name: "Key",
                table: "HolderListChange",
                type: "character varying(128)",
                maxLength: 128,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                SET LOCAL lock_timeout = '5s';
                DROP TRIGGER IF EXISTS "HolderListChange_InstitutionalHoldingInsert" ON "InstitutionalHolding";
                DROP TRIGGER IF EXISTS "HolderListChange_InstitutionalHoldingUpdate" ON "InstitutionalHolding";
                DROP TRIGGER IF EXISTS "HolderListChange_InstitutionalHoldingDelete" ON "InstitutionalHolding";
                DROP TRIGGER IF EXISTS "HolderListChange_InstitutionalHoldingTruncate" ON "InstitutionalHolding";
                DROP FUNCTION IF EXISTS "HolderListChange_HoldingRows"();
                DROP FUNCTION IF EXISTS "HolderListChange_HoldingReportDate"(date);
                DELETE FROM "HolderListChange" WHERE "Key" LIKE 'holdings%';
                """
            );
            migrationBuilder.AlterColumn<string>(
                name: "Key",
                table: "HolderListChange",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(128)",
                oldMaxLength: 128);
        }
    }
}
