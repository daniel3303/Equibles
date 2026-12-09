using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class AddCrowdfundingOfferingsAndMarketWideFormD : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Form D now covers filers that are no held issuer; the owner check from the issuer
            // retarget would refuse them.
            migrationBuilder.Sql(
                "ALTER TABLE \"FormDFiling\" DROP CONSTRAINT IF EXISTS \"CK_FormDFiling_CanonicalOwnerNotNull\";"
            );

            migrationBuilder.AlterColumn<Guid>(
                name: "EquityIssuerId",
                table: "FormDFiling",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "FileNumber",
                table: "FormDFiling",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FilerCik",
                table: "FormDFiling",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            // A stored notice, or one an older binary stores during the rollout, has no file number
            // yet, so it is its own offering until the market-wide reader reads its header.
            migrationBuilder.AddColumn<bool>(
                name: "IsLatestNotice",
                table: "FormDFiling",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "CrowdfundingOffering",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FormType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FilingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    FilerCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    FileNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    IsLatestNotice = table.Column<bool>(type: "boolean", nullable: false),
                    WithdrawalDate = table.Column<DateOnly>(type: "date", nullable: true),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: true),
                    IssuerName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    LegalForm = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Jurisdiction = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DateOrganized = table.Column<DateOnly>(type: "date", nullable: true),
                    City = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    StateOrCountry = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Website = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    IntermediaryName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    IntermediaryCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    IntermediaryCompensation = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    SecurityType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SecurityDescription = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    SecurityCount = table.Column<decimal>(type: "numeric", nullable: true),
                    Price = table.Column<decimal>(type: "numeric", nullable: true),
                    TargetAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    MaximumAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    OversubscriptionAccepted = table.Column<bool>(type: "boolean", nullable: true),
                    OversubscriptionAllocation = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    OversubscriptionDescription = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    Deadline = table.Column<DateOnly>(type: "date", nullable: true),
                    EmployeeCount = table.Column<int>(type: "integer", nullable: true),
                    ReportPeriod = table.Column<DateOnly>(type: "date", nullable: true),
                    ProgressUpdate = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    AmendmentDescription = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    TotalAssets = table.Column<decimal>(type: "numeric", nullable: true),
                    TotalAssetsPriorYear = table.Column<decimal>(type: "numeric", nullable: true),
                    Cash = table.Column<decimal>(type: "numeric", nullable: true),
                    CashPriorYear = table.Column<decimal>(type: "numeric", nullable: true),
                    AccountsReceivable = table.Column<decimal>(type: "numeric", nullable: true),
                    AccountsReceivablePriorYear = table.Column<decimal>(type: "numeric", nullable: true),
                    ShortTermDebt = table.Column<decimal>(type: "numeric", nullable: true),
                    ShortTermDebtPriorYear = table.Column<decimal>(type: "numeric", nullable: true),
                    LongTermDebt = table.Column<decimal>(type: "numeric", nullable: true),
                    LongTermDebtPriorYear = table.Column<decimal>(type: "numeric", nullable: true),
                    Revenue = table.Column<decimal>(type: "numeric", nullable: true),
                    RevenuePriorYear = table.Column<decimal>(type: "numeric", nullable: true),
                    CostOfGoodsSold = table.Column<decimal>(type: "numeric", nullable: true),
                    CostOfGoodsSoldPriorYear = table.Column<decimal>(type: "numeric", nullable: true),
                    TaxesPaid = table.Column<decimal>(type: "numeric", nullable: true),
                    TaxesPaidPriorYear = table.Column<decimal>(type: "numeric", nullable: true),
                    NetIncome = table.Column<decimal>(type: "numeric", nullable: true),
                    NetIncomePriorYear = table.Column<decimal>(type: "numeric", nullable: true),
                    CreationTime = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CrowdfundingOffering", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CrowdfundingOffering_EquityIssuer_EquityIssuerId",
                        column: x => x.EquityIssuerId,
                        principalTable: "EquityIssuer",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FormDFiling_FileNumber_FilingDate",
                table: "FormDFiling",
                columns: new[] { "FileNumber", "FilingDate" });

            migrationBuilder.CreateIndex(
                name: "IX_FormDFiling_FilerCik_FilingDate",
                table: "FormDFiling",
                columns: new[] { "FilerCik", "FilingDate" });

            migrationBuilder.CreateIndex(
                name: "IX_FormDFiling_IsLatestNotice_FilingDate",
                table: "FormDFiling",
                columns: new[] { "IsLatestNotice", "FilingDate" });

            migrationBuilder.CreateIndex(
                name: "IX_CrowdfundingOffering_AccessionNumber",
                table: "CrowdfundingOffering",
                column: "AccessionNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CrowdfundingOffering_EquityIssuerId_FilingDate",
                table: "CrowdfundingOffering",
                columns: new[] { "EquityIssuerId", "FilingDate" });

            migrationBuilder.CreateIndex(
                name: "IX_CrowdfundingOffering_FileNumber_FilingDate",
                table: "CrowdfundingOffering",
                columns: new[] { "FileNumber", "FilingDate" });

            migrationBuilder.CreateIndex(
                name: "IX_CrowdfundingOffering_FilerCik_FilingDate",
                table: "CrowdfundingOffering",
                columns: new[] { "FilerCik", "FilingDate" });

            migrationBuilder.CreateIndex(
                name: "IX_CrowdfundingOffering_FilingDate",
                table: "CrowdfundingOffering",
                column: "FilingDate");

            migrationBuilder.CreateIndex(
                name: "IX_CrowdfundingOffering_IsLatestNotice_FilingDate",
                table: "CrowdfundingOffering",
                columns: new[] { "IsLatestNotice", "FilingDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CrowdfundingOffering");

            migrationBuilder.DropIndex(
                name: "IX_FormDFiling_FileNumber_FilingDate",
                table: "FormDFiling");

            migrationBuilder.DropIndex(
                name: "IX_FormDFiling_FilerCik_FilingDate",
                table: "FormDFiling");

            migrationBuilder.DropIndex(
                name: "IX_FormDFiling_IsLatestNotice_FilingDate",
                table: "FormDFiling");

            migrationBuilder.DropColumn(
                name: "FileNumber",
                table: "FormDFiling");

            migrationBuilder.DropColumn(
                name: "FilerCik",
                table: "FormDFiling");

            migrationBuilder.DropColumn(
                name: "IsLatestNotice",
                table: "FormDFiling");

            // Notices of filers that are no held issuer have no owner the restored column could keep.
            migrationBuilder.Sql("DELETE FROM \"FormDFiling\" WHERE \"EquityIssuerId\" IS NULL;");

            migrationBuilder.AlterColumn<Guid>(
                name: "EquityIssuerId",
                table: "FormDFiling",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.Sql(
                "ALTER TABLE \"FormDFiling\" ADD CONSTRAINT \"CK_FormDFiling_CanonicalOwnerNotNull\" CHECK (\"EquityIssuerId\" IS NOT NULL);"
            );
        }
    }
}
