using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Moves an issuer's holder list change key on every committed write to its Forms 3, 4 and 5:
    /// statement triggers with transition tables on InsiderTransaction (rows inserted, deleted or
    /// changed) and InsiderOwner (owners changed, mapped to the issuers they report at), and the
    /// table-wide insider key on TRUNCATE. The key column widens to hold 'insider:' and a uuid,
    /// which needs no rewrite. Its locks wait at most 5 s: queued behind a long write, a trigger's
    /// lock would hold every write of that table behind it.
    /// </summary>
    public partial class TrackInsiderHolderListChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.AlterColumn<string>(
                name: "Key",
                table: "HolderListChange",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32);

            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION "HolderListChange_InsiderRows"() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    -- One row per issuer per statement; a row an UPDATE left as it was moves nothing.
                    IF TG_OP = 'INSERT' THEN
                        INSERT INTO "HolderListChange" ("Key", "Weight")
                        SELECT DISTINCT 'insider:' || n."EquityIssuerId", 1 FROM new_rows AS n;
                    ELSIF TG_OP = 'UPDATE' THEN
                        INSERT INTO "HolderListChange" ("Key", "Weight")
                        SELECT DISTINCT 'insider:' || touched.issuer, 1
                        FROM old_rows AS o
                        FULL JOIN new_rows AS n ON n."Id" = o."Id"
                        CROSS JOIN LATERAL (VALUES (o."EquityIssuerId"), (n."EquityIssuerId")) AS touched(issuer)
                        WHERE o IS DISTINCT FROM n AND touched.issuer IS NOT NULL;
                    ELSE
                        INSERT INTO "HolderListChange" ("Key", "Weight")
                        SELECT DISTINCT 'insider:' || o."EquityIssuerId", 1 FROM old_rows AS o;
                    END IF;
                    RETURN NULL;
                END
                $$;

                CREATE OR REPLACE FUNCTION "HolderListChange_InsiderOwners"() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    -- A new owner has no rows yet, and a deleted one cascades to its rows, whose
                    -- own trigger fires; a changed owner moves every issuer it reported at.
                    WITH changed AS (
                        SELECT touched.owner
                        FROM old_rows AS o
                        FULL JOIN new_rows AS n ON n."Id" = o."Id"
                        CROSS JOIN LATERAL (VALUES (o."Id"), (n."Id")) AS touched(owner)
                        WHERE o IS DISTINCT FROM n AND touched.owner IS NOT NULL
                    )
                    INSERT INTO "HolderListChange" ("Key", "Weight")
                    SELECT DISTINCT 'insider:' || t."EquityIssuerId", 1
                    FROM "InsiderTransaction" AS t
                    WHERE t."InsiderOwnerId" IN (SELECT owner FROM changed)
                    UNION ALL
                    -- A first filing that commits concurrently may be invisible to this trigger.
                    SELECT 'insider:owners', 1 WHERE EXISTS (SELECT 1 FROM changed);
                    RETURN NULL;
                END
                $$;

                CREATE TRIGGER "HolderListChange_InsiderTransactionInsert"
                    AFTER INSERT ON "InsiderTransaction" REFERENCING NEW TABLE AS new_rows
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_InsiderRows"();
                CREATE TRIGGER "HolderListChange_InsiderTransactionUpdate"
                    AFTER UPDATE ON "InsiderTransaction" REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_InsiderRows"();
                CREATE TRIGGER "HolderListChange_InsiderTransactionDelete"
                    AFTER DELETE ON "InsiderTransaction" REFERENCING OLD TABLE AS old_rows
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_InsiderRows"();
                CREATE TRIGGER "HolderListChange_InsiderTransactionTruncate"
                    AFTER TRUNCATE ON "InsiderTransaction"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('insider');
                CREATE TRIGGER "HolderListChange_InsiderOwnerUpdate"
                    AFTER UPDATE ON "InsiderOwner" REFERENCING OLD TABLE AS old_rows NEW TABLE AS new_rows
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_InsiderOwners"();
                CREATE TRIGGER "HolderListChange_InsiderOwnerTruncate"
                    AFTER TRUNCATE ON "InsiderOwner"
                    FOR EACH STATEMENT EXECUTE FUNCTION "HolderListChange_Bump"('insider');
                """
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                SET LOCAL lock_timeout = '5s';
                DROP TRIGGER IF EXISTS "HolderListChange_InsiderTransactionInsert" ON "InsiderTransaction";
                DROP TRIGGER IF EXISTS "HolderListChange_InsiderTransactionUpdate" ON "InsiderTransaction";
                DROP TRIGGER IF EXISTS "HolderListChange_InsiderTransactionDelete" ON "InsiderTransaction";
                DROP TRIGGER IF EXISTS "HolderListChange_InsiderTransactionTruncate" ON "InsiderTransaction";
                DROP TRIGGER IF EXISTS "HolderListChange_InsiderOwnerUpdate" ON "InsiderOwner";
                DROP TRIGGER IF EXISTS "HolderListChange_InsiderOwnerTruncate" ON "InsiderOwner";
                DROP FUNCTION IF EXISTS "HolderListChange_InsiderRows"();
                DROP FUNCTION IF EXISTS "HolderListChange_InsiderOwners"();
                DELETE FROM "HolderListChange" WHERE "Key" LIKE 'insider%';
                """
            );
            migrationBuilder.AlterColumn<string>(
                name: "Key",
                table: "HolderListChange",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64);
        }
    }
}
