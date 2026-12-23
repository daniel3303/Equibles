using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddGovernmentSubcontracts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GovernmentSubcontract",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FiscalYear = table.Column<int>(type: "integer", nullable: false),
                    PrimeUei = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    PrimeName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    PrimeEquityIssuerId = table.Column<Guid>(type: "uuid", nullable: true),
                    SubcontractorUei = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    SubcontractorName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    SubcontractorEquityIssuerId = table.Column<Guid>(type: "uuid", nullable: true),
                    ReportCount = table.Column<int>(type: "integer", nullable: false),
                    FirstActionDate = table.Column<DateOnly>(type: "date", nullable: false),
                    LastActionDate = table.Column<DateOnly>(type: "date", nullable: false),
                    LatestPrimeAwardKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    LatestAwardingAgency = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    LatestDescription = table.Column<string>(type: "text", nullable: true),
                    CreationTime = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GovernmentSubcontract", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "GovernmentSubcontractParty",
                columns: table => new
                {
                    Uei = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    Name = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    NameAsOf = table.Column<DateOnly>(type: "date", nullable: false),
                    CountryCode = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: true),
                    ReportedParentNames = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    RecipientId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ProfileNames = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ParentNames = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ProfileReadAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ProfileFailedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: true),
                    Match = table.Column<int>(type: "integer", nullable: false),
                    MatchingVersion = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GovernmentSubcontractParty", x => x.Uei);
                });

            migrationBuilder.CreateTable(
                name: "GovernmentSubcontractScan",
                columns: table => new
                {
                    FiscalYear = table.Column<int>(type: "integer", nullable: false),
                    PendingFileName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    PendingFileUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    RequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ImportedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ReportCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GovernmentSubcontractScan", x => x.FiscalYear);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GovernmentSubcontract_FiscalYear_PrimeUei_SubcontractorUei",
                table: "GovernmentSubcontract",
                columns: new[] { "FiscalYear", "PrimeUei", "SubcontractorUei" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GovernmentSubcontract_PrimeEquityIssuerId",
                table: "GovernmentSubcontract",
                column: "PrimeEquityIssuerId");

            migrationBuilder.CreateIndex(
                name: "IX_GovernmentSubcontract_PrimeUei",
                table: "GovernmentSubcontract",
                column: "PrimeUei");

            migrationBuilder.CreateIndex(
                name: "IX_GovernmentSubcontract_SubcontractorEquityIssuerId",
                table: "GovernmentSubcontract",
                column: "SubcontractorEquityIssuerId");

            migrationBuilder.CreateIndex(
                name: "IX_GovernmentSubcontract_SubcontractorUei",
                table: "GovernmentSubcontract",
                column: "SubcontractorUei");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GovernmentSubcontract");

            migrationBuilder.DropTable(
                name: "GovernmentSubcontractParty");

            migrationBuilder.DropTable(
                name: "GovernmentSubcontractScan");
        }
    }
}
