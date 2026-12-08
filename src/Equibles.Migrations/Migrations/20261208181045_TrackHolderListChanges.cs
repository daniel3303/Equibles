using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// The holder list's change log: statement triggers on the holder-level, N-PORT, filing and
    /// holder tables add one row per key per writing transaction, so a cached holder list knows the
    /// moment such a write commits. Also vacuums InstitutionalFiling as often as the holdings
    /// table, since every 13F flush now rewrites its filing's rollup. Its locks wait at most 5 s:
    /// queued behind a long write, a trigger's lock would hold every read of that table behind it.
    /// </summary>
    public partial class TrackHolderListChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HolderListChange",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Weight = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HolderListChange", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_HolderListChange_Key_Weight",
                table: "HolderListChange",
                columns: new[] { "Key", "Weight" });

            migrationBuilder.Sql(
                """
                SET LOCAL lock_timeout = '5s';
                ALTER TABLE "InstitutionalFiling" SET (autovacuum_vacuum_scale_factor = 0.02);

                CREATE OR REPLACE FUNCTION "HolderListChange_Bump"() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    -- One row per key per transaction: the transaction-local setting survives
                    -- until commit or rollback, a rolled-back savepoint included.
                    IF current_setting('equibles.holder_list_change_' || TG_ARGV[0], true)
                        IS DISTINCT FROM 'on' THEN
                        PERFORM set_config('equibles.holder_list_change_' || TG_ARGV[0], 'on', true);
                        INSERT INTO "HolderListChange" ("Key", "Weight") VALUES (TG_ARGV[0], 1);
                    END IF;
                    RETURN NULL;
                END
                $$;

                CREATE TRIGGER "HolderListChange_HolderRollup"
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "HolderRollup"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('holder_links');
                CREATE TRIGGER "HolderListChange_FundSeriesHolderLink"
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "FundSeriesHolderLink"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('holder_links');
                CREATE TRIGGER "HolderListChange_InstitutionalHolderProfile"
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "InstitutionalHolderProfile"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('holder_profiles');
                CREATE TRIGGER "HolderListChange_HolderSuccession"
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "HolderSuccession"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('holder_successions');
                CREATE TRIGGER "HolderListChange_HolderQuarterlyMetrics"
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "HolderQuarterlyMetrics"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('holder_metrics');
                CREATE TRIGGER "HolderListChange_NportFiling"
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "NportFiling"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('nport');
                CREATE TRIGGER "HolderListChange_NportHolding"
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "NportHolding"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('nport');
                CREATE TRIGGER "HolderListChange_FundSeries"
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "FundSeries"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('nport');
                CREATE TRIGGER "HolderListChange_InstitutionalFiling"
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "InstitutionalFiling"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('institutional_filings');
                CREATE TRIGGER "HolderListChange_InstitutionalHolder"
                    AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON "InstitutionalHolder"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('institutional_holders');
                """
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                SET LOCAL lock_timeout = '5s';
                DROP TRIGGER IF EXISTS "HolderListChange_HolderRollup" ON "HolderRollup";
                DROP TRIGGER IF EXISTS "HolderListChange_FundSeriesHolderLink" ON "FundSeriesHolderLink";
                DROP TRIGGER IF EXISTS "HolderListChange_InstitutionalHolderProfile" ON "InstitutionalHolderProfile";
                DROP TRIGGER IF EXISTS "HolderListChange_HolderSuccession" ON "HolderSuccession";
                DROP TRIGGER IF EXISTS "HolderListChange_HolderQuarterlyMetrics" ON "HolderQuarterlyMetrics";
                DROP TRIGGER IF EXISTS "HolderListChange_NportFiling" ON "NportFiling";
                DROP TRIGGER IF EXISTS "HolderListChange_NportHolding" ON "NportHolding";
                DROP TRIGGER IF EXISTS "HolderListChange_FundSeries" ON "FundSeries";
                DROP TRIGGER IF EXISTS "HolderListChange_InstitutionalFiling" ON "InstitutionalFiling";
                DROP TRIGGER IF EXISTS "HolderListChange_InstitutionalHolder" ON "InstitutionalHolder";
                DROP FUNCTION IF EXISTS "HolderListChange_Bump"();
                ALTER TABLE "InstitutionalFiling" RESET (autovacuum_vacuum_scale_factor);
                """
            );

            migrationBuilder.DropTable(
                name: "HolderListChange");
        }
    }
}
