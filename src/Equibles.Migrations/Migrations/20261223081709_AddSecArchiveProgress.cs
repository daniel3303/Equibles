using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddSecArchiveProgress : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SecArchiveProgress",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CallerScope = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SelectionKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Cik = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    SelectionVersion = table.Column<int>(type: "integer", nullable: false),
                    SelectionDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    FiledFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    FiledThrough = table.Column<DateOnly>(type: "date", nullable: false),
                    Checkpoint = table.Column<string>(type: "text", nullable: true),
                    Phase = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConsecutiveFailures = table.Column<int>(type: "integer", nullable: false),
                    LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                    LeaseExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastProgressAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastVerifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SelectedCount = table.Column<int>(type: "integer", nullable: false),
                    VerifiedCount = table.Column<int>(type: "integer", nullable: false),
                    AssociationOnlyCount = table.Column<int>(type: "integer", nullable: false),
                    UnresolvedCount = table.Column<int>(type: "integer", nullable: false),
                    AwaitingChunksCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SecArchiveProgress", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SecSubmissionParty",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Cik = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    BlockOrdinal = table.Column<int>(type: "integer", nullable: false),
                    ConformedName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    FileNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FilingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Form = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    HeaderSource = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    EvidenceDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SecSubmissionParty", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SecArchiveProgress_CallerScope_NextAttemptAt_LeaseExpiresAt",
                table: "SecArchiveProgress",
                columns: new[] { "CallerScope", "NextAttemptAt", "LeaseExpiresAt" });

            migrationBuilder.CreateIndex(
                name: "IX_SecArchiveProgress_CallerScope_SelectionKey",
                table: "SecArchiveProgress",
                columns: new[] { "CallerScope", "SelectionKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SecSubmissionParty_AccessionNumber_Role_Cik_BlockOrdinal",
                table: "SecSubmissionParty",
                columns: new[] { "AccessionNumber", "Role", "Cik", "BlockOrdinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SecSubmissionParty_Cik_FilingDate",
                table: "SecSubmissionParty",
                columns: new[] { "Cik", "FilingDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SecArchiveProgress");

            migrationBuilder.DropTable(
                name: "SecSubmissionParty");
        }
    }
}
