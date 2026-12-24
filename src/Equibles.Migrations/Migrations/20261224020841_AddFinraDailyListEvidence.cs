using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFinraDailyListEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "OtcExtensionId",
                table: "ShortInterest",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "FinraDailyListSnapshot",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ScopeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FromDate = table.Column<DateOnly>(type: "date", nullable: true),
                    ThroughDate = table.Column<DateOnly>(type: "date", nullable: true),
                    Revision = table.Column<string>(type: "text", nullable: true),
                    RetrievedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    SourceTotal = table.Column<int>(type: "integer", nullable: false),
                    ReceivedTotal = table.Column<int>(type: "integer", nullable: false),
                    PageManifestJson = table.Column<string>(type: "jsonb", nullable: false),
                    Digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    SupersedesId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FinraDailyListSnapshot", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FinraDailyListSnapshot_FinraDailyListSnapshot_SupersedesId",
                        column: x => x.SupersedesId,
                        principalTable: "FinraDailyListSnapshot",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FinraDailyListEntry",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SnapshotId = table.Column<Guid>(type: "uuid", nullable: false),
                    OtcDailyListId = table.Column<string>(type: "text", nullable: false),
                    DividendMasterId = table.Column<string>(type: "text", nullable: true),
                    DailyListDatetime = table.Column<string>(type: "text", nullable: true),
                    ExDateText = table.Column<string>(type: "text", nullable: true),
                    PublishedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CalendarDay = table.Column<DateOnly>(type: "date", nullable: false),
                    ExDate = table.Column<DateOnly>(type: "date", nullable: true),
                    EventCode = table.Column<string>(type: "text", nullable: true),
                    Reason = table.Column<string>(type: "text", nullable: true),
                    OldSymbol = table.Column<string>(type: "text", nullable: true),
                    NewSymbol = table.Column<string>(type: "text", nullable: true),
                    OldMarket = table.Column<string>(type: "text", nullable: true),
                    NewMarket = table.Column<string>(type: "text", nullable: true),
                    OldClass = table.Column<string>(type: "text", nullable: true),
                    NewClass = table.Column<string>(type: "text", nullable: true),
                    AddFlag = table.Column<string>(type: "text", nullable: true),
                    DeleteFlag = table.Column<string>(type: "text", nullable: true),
                    ChangeSymbolFlag = table.Column<string>(type: "text", nullable: true),
                    ForwardRate = table.Column<string>(type: "text", nullable: true),
                    ReverseRate = table.Column<string>(type: "text", nullable: true),
                    OldAdrRate = table.Column<string>(type: "text", nullable: true),
                    NewAdrRate = table.Column<string>(type: "text", nullable: true),
                    PayloadJson = table.Column<string>(type: "jsonb", nullable: false),
                    PayloadDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SupersedesEntryId = table.Column<Guid>(type: "uuid", nullable: true),
                    Disposition = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FinraDailyListEntry", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FinraDailyListEntry_FinraDailyListEntry_SupersedesEntryId",
                        column: x => x.SupersedesEntryId,
                        principalTable: "FinraDailyListEntry",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_FinraDailyListEntry_FinraDailyListSnapshot_SnapshotId",
                        column: x => x.SnapshotId,
                        principalTable: "FinraDailyListSnapshot",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FinraDailyListHead",
                columns: table => new
                {
                    ScopeHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SnapshotId = table.Column<Guid>(type: "uuid", nullable: true),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    State = table.Column<int>(type: "integer", nullable: false),
                    PendingReconciliationsJson = table.Column<string>(type: "jsonb", nullable: true),
                    VerifiedThrough = table.Column<DateOnly>(type: "date", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FinraDailyListHead", x => x.ScopeHash);
                    table.ForeignKey(
                        name: "FK_FinraDailyListHead_FinraDailyListSnapshot_SnapshotId",
                        column: x => x.SnapshotId,
                        principalTable: "FinraDailyListSnapshot",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FinraDailyListEntry_DividendMasterId_PublishedAt",
                table: "FinraDailyListEntry",
                columns: new[] { "DividendMasterId", "PublishedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_FinraDailyListEntry_NewSymbol_ExDate",
                table: "FinraDailyListEntry",
                columns: new[] { "NewSymbol", "ExDate" });

            migrationBuilder.CreateIndex(
                name: "IX_FinraDailyListEntry_OldSymbol_ExDate",
                table: "FinraDailyListEntry",
                columns: new[] { "OldSymbol", "ExDate" });

            migrationBuilder.CreateIndex(
                name: "IX_FinraDailyListEntry_SnapshotId_OtcDailyListId_PayloadDigest",
                table: "FinraDailyListEntry",
                columns: new[] { "SnapshotId", "OtcDailyListId", "PayloadDigest" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FinraDailyListEntry_SupersedesEntryId",
                table: "FinraDailyListEntry",
                column: "SupersedesEntryId");

            migrationBuilder.CreateIndex(
                name: "IX_FinraDailyListHead_SnapshotId",
                table: "FinraDailyListHead",
                column: "SnapshotId");

            migrationBuilder.CreateIndex(
                name: "IX_FinraDailyListSnapshot_ScopeHash_Digest_Revision",
                table: "FinraDailyListSnapshot",
                columns: new[] { "ScopeHash", "Digest", "Revision" },
                unique: true,
                filter: "\"State\" = 1")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_FinraDailyListSnapshot_SupersedesId",
                table: "FinraDailyListSnapshot",
                column: "SupersedesId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                LOCK TABLE "FinraDailyListHead", "FinraDailyListSnapshot", "FinraDailyListEntry", "ShortInterest"
                    IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (SELECT FROM "FinraDailyListSnapshot")
                        OR EXISTS (SELECT FROM "FinraDailyListEntry")
                        OR EXISTS (SELECT FROM "FinraDailyListHead")
                        OR EXISTS (SELECT FROM "ShortInterest" WHERE "OtcExtensionId" IS NOT NULL)
                    THEN
                        RAISE EXCEPTION 'Downgrade would drop stored FINRA Daily List evidence or extension markers.';
                    END IF;
                END;
                $$;
                """
            );

            migrationBuilder.DropTable(
                name: "FinraDailyListEntry");

            migrationBuilder.DropTable(
                name: "FinraDailyListHead");

            migrationBuilder.DropTable(
                name: "FinraDailyListSnapshot");

            migrationBuilder.DropColumn(
                name: "OtcExtensionId",
                table: "ShortInterest");
        }
    }
}
