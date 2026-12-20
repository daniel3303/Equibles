using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddIdentityEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IdentityObservation",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Cik = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Isin = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Cusip = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Symbol = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Venue = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Name = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    StatedAssetClass = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    StatedSecurityType = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    StatedSecurityGroup = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Standing = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdentityObservation", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IdentityObservationSet",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    SetHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ObservationIds = table.Column<List<long>>(type: "bigint[]", nullable: false),
                    ObservationCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdentityObservationSet", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IdentityCapture",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FeedKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SubjectKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    SourceUrl = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    RequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RequestsSent = table.Column<int>(type: "integer", nullable: false),
                    LastRequestSentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CapturedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SourceAvailableAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AvailabilityBasis = table.Column<int>(type: "integer", nullable: false),
                    HttpLastModified = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    HttpETag = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ParserVersion = table.Column<int>(type: "integer", nullable: false),
                    StatedEffectiveOn = table.Column<DateOnly>(type: "date", nullable: true),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    FailureCode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    ExceptionType = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RowsRead = table.Column<int>(type: "integer", nullable: false),
                    RowsUnusable = table.Column<int>(type: "integer", nullable: false),
                    RowsKept = table.Column<int>(type: "integer", nullable: false),
                    ObservationSetId = table.Column<long>(type: "bigint", nullable: true),
                    CorrectsCaptureId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IdentityCapture", x => x.Id);
                    table.CheckConstraint("CK_IdentityCapture_Availability", "(\"AvailabilityBasis\" = 2) = (\"SourceAvailableAt\" IS NOT NULL)");
                    table.CheckConstraint("CK_IdentityCapture_Correction", "\"CorrectsCaptureId\" <> \"Id\"");
                    table.CheckConstraint("CK_IdentityCapture_Evidence", "(\"Outcome\" = 1) = (\"ObservationSetId\" IS NOT NULL) AND (\"Outcome\" <> 1 OR \"Sha256\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_IdentityCapture_IdentityCapture_CorrectsCaptureId",
                        column: x => x.CorrectsCaptureId,
                        principalTable: "IdentityCapture",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_IdentityCapture_IdentityObservationSet_ObservationSetId",
                        column: x => x.ObservationSetId,
                        principalTable: "IdentityObservationSet",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IdentityCapture_CorrectsCaptureId",
                table: "IdentityCapture",
                column: "CorrectsCaptureId");

            migrationBuilder.CreateIndex(
                name: "IX_IdentityCapture_FeedKey_StatedEffectiveOn",
                table: "IdentityCapture",
                columns: new[] { "FeedKey", "StatedEffectiveOn" });

            migrationBuilder.CreateIndex(
                name: "IX_IdentityCapture_FeedKey_SubjectKey_CapturedAt",
                table: "IdentityCapture",
                columns: new[] { "FeedKey", "SubjectKey", "CapturedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_IdentityCapture_ObservationSetId",
                table: "IdentityCapture",
                column: "ObservationSetId");

            migrationBuilder.CreateIndex(
                name: "IX_IdentityObservation_ContentHash",
                table: "IdentityObservation",
                column: "ContentHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IdentityObservation_Cusip",
                table: "IdentityObservation",
                column: "Cusip");

            migrationBuilder.CreateIndex(
                name: "IX_IdentityObservation_Isin",
                table: "IdentityObservation",
                column: "Isin");

            migrationBuilder.CreateIndex(
                name: "IX_IdentityObservation_Symbol",
                table: "IdentityObservation",
                column: "Symbol");

            migrationBuilder.CreateIndex(
                name: "IX_IdentityObservationSet_SetHash",
                table: "IdentityObservationSet",
                column: "SetHash",
                unique: true);

            // Evidence is appended and never changed: a correction is a new capture. Per statement,
            // so a statement that matches no row is refused too.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION identity_evidence_append_only() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '% on % refused: identity evidence is append-only', TG_OP, TG_TABLE_NAME;
                END $$;

                CREATE TRIGGER "TR_IdentityObservation_AppendOnly"
                    BEFORE UPDATE OR DELETE OR TRUNCATE ON "IdentityObservation"
                    FOR EACH STATEMENT EXECUTE FUNCTION identity_evidence_append_only();
                CREATE TRIGGER "TR_IdentityObservationSet_AppendOnly"
                    BEFORE UPDATE OR DELETE OR TRUNCATE ON "IdentityObservationSet"
                    FOR EACH STATEMENT EXECUTE FUNCTION identity_evidence_append_only();
                CREATE TRIGGER "TR_IdentityCapture_AppendOnly"
                    BEFORE UPDATE OR DELETE OR TRUNCATE ON "IdentityCapture"
                    FOR EACH STATEMENT EXECUTE FUNCTION identity_evidence_append_only();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing can rebuild evidence, so a rollback never drops any. The lock keeps a recorder
            // from adding a row between this check and the drop.
            migrationBuilder.Sql(
                """
                LOCK TABLE "IdentityCapture", "IdentityObservation", "IdentityObservationSet" IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "IdentityCapture")
                        OR EXISTS (SELECT 1 FROM "IdentityObservation")
                        OR EXISTS (SELECT 1 FROM "IdentityObservationSet") THEN
                        RAISE EXCEPTION 'AddIdentityEvidence cannot be reverted: it would drop stored identity evidence';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropTable(
                name: "IdentityCapture");

            migrationBuilder.DropTable(
                name: "IdentityObservation");

            migrationBuilder.DropTable(
                name: "IdentityObservationSet");

            migrationBuilder.Sql("DROP FUNCTION identity_evidence_append_only();");
        }
    }
}
