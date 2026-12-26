using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddFundClassFees : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FundClassFee",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ClassId = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    SeriesId = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    ClassName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    RegistrantCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    AccessionNumber = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    FormType = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    FilingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ProspectusDate = table.Column<DateOnly>(type: "date", nullable: true),
                    EffectiveDate = table.Column<DateOnly>(type: "date", nullable: true),
                    ManagementFee = table.Column<decimal>(type: "numeric(12,8)", precision: 12, scale: 8, nullable: true),
                    DistributionFee = table.Column<decimal>(type: "numeric(12,8)", precision: 12, scale: 8, nullable: true),
                    NonPlanDistributionFee = table.Column<decimal>(type: "numeric(12,8)", precision: 12, scale: 8, nullable: true),
                    OtherExpenses = table.Column<decimal>(type: "numeric(12,8)", precision: 12, scale: 8, nullable: true),
                    AcquiredFundFees = table.Column<decimal>(type: "numeric(12,8)", precision: 12, scale: 8, nullable: true),
                    TotalExpenses = table.Column<decimal>(type: "numeric(12,8)", precision: 12, scale: 8, nullable: true),
                    FeeWaiver = table.Column<decimal>(type: "numeric(12,8)", precision: 12, scale: 8, nullable: true),
                    NetExpenses = table.Column<decimal>(type: "numeric(12,8)", precision: 12, scale: 8, nullable: true),
                    WaiverEndDate = table.Column<DateOnly>(type: "date", nullable: true),
                    FiledDecimals = table.Column<int>(type: "integer", nullable: true),
                    SetAside = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    DataSetFileName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    ImportedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FundClassFee", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProspectusDataSetImport",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    FileName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    ParserVersion = table.Column<int>(type: "integer", nullable: false),
                    FeeCount = table.Column<int>(type: "integer", nullable: false),
                    ProposalCount = table.Column<int>(type: "integer", nullable: false),
                    UnattributedCount = table.Column<int>(type: "integer", nullable: false),
                    ImportedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastFailureAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastFailure = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProspectusDataSetImport", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FundClassFee_AccessionNumber_ClassId",
                table: "FundClassFee",
                columns: new[] { "AccessionNumber", "ClassId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FundClassFee_ClassId_FilingDate",
                table: "FundClassFee",
                columns: new[] { "ClassId", "FilingDate" });

            migrationBuilder.CreateIndex(
                name: "IX_FundClassFee_SeriesId",
                table: "FundClassFee",
                column: "SeriesId");

            migrationBuilder.CreateIndex(
                name: "IX_ProspectusDataSetImport_FileName",
                table: "ProspectusDataSetImport",
                column: "FileName",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FundClassFee");

            migrationBuilder.DropTable(
                name: "ProspectusDataSetImport");
        }
    }
}
