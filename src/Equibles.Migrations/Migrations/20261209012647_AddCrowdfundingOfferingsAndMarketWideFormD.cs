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
            // The 2026-09-12 owner expansion pinned every Form D row to an issuer with a raw check
            // the model never knew; a market-wide notice from an unlisted filer has no issuer.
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
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FilerCik",
                table: "FormDFiling",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsLatestNotice",
                table: "FormDFiling",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Stored notices have no file number yet, so each stands alone and is its own latest
            // notice until the market-wide reader reads its header and joins it to a chain; the
            // default covers rows the previous binary still writes during the rollout.
            migrationBuilder.Sql(
                "ALTER TABLE \"FormDFiling\" ALTER COLUMN \"IsLatestNotice\" SET DEFAULT TRUE;"
            );
            migrationBuilder.Sql("UPDATE \"FormDFiling\" SET \"IsLatestNotice\" = TRUE;");

            migrationBuilder.CreateTable(
                name: "CrowdfundingOffering",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AccessionNumber = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FormType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    FilingDate = table.Column<DateOnly>(type: "date", nullable: false),
                    FileNumber = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    FilerCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    EquityIssuerId = table.Column<Guid>(type: "uuid", nullable: true),
                    IsLatestNotice = table.Column<bool>(type: "boolean", nullable: false),
                    WithdrawnOn = table.Column<DateOnly>(type: "date", nullable: true),
                    IssuerName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    LegalForm = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    Jurisdiction = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DateOrganized = table.Column<DateOnly>(type: "date", nullable: true),
                    City = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    StateOrCountry = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Website = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    IntermediaryName = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    IntermediaryCik = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    SecurityType = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    SecurityDescription = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    SecuritiesOffered = table.Column<decimal>(type: "numeric", nullable: true),
                    Price = table.Column<decimal>(type: "numeric", nullable: true),
                    TargetAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    MaximumAmount = table.Column<decimal>(type: "numeric", nullable: true),
                    OversubscriptionAccepted = table.Column<bool>(type: "boolean", nullable: true),
                    OversubscriptionAllocation = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    Deadline = table.Column<DateOnly>(type: "date", nullable: true),
                    EmployeeCount = table.Column<int>(type: "integer", nullable: true),
                    ProgressUpdate = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    ReportPeriodEnd = table.Column<DateOnly>(type: "date", nullable: true),
                    MostRecentFiscalYear_TotalAssets = table.Column<decimal>(type: "numeric", nullable: true),
                    MostRecentFiscalYear_Cash = table.Column<decimal>(type: "numeric", nullable: true),
                    MostRecentFiscalYear_AccountsReceivable = table.Column<decimal>(type: "numeric", nullable: true),
                    MostRecentFiscalYear_ShortTermDebt = table.Column<decimal>(type: "numeric", nullable: true),
                    MostRecentFiscalYear_LongTermDebt = table.Column<decimal>(type: "numeric", nullable: true),
                    MostRecentFiscalYear_Revenue = table.Column<decimal>(type: "numeric", nullable: true),
                    MostRecentFiscalYear_CostOfGoodsSold = table.Column<decimal>(type: "numeric", nullable: true),
                    MostRecentFiscalYear_TaxesPaid = table.Column<decimal>(type: "numeric", nullable: true),
                    MostRecentFiscalYear_NetIncome = table.Column<decimal>(type: "numeric", nullable: true),
                    PriorFiscalYear_TotalAssets = table.Column<decimal>(type: "numeric", nullable: true),
                    PriorFiscalYear_Cash = table.Column<decimal>(type: "numeric", nullable: true),
                    PriorFiscalYear_AccountsReceivable = table.Column<decimal>(type: "numeric", nullable: true),
                    PriorFiscalYear_ShortTermDebt = table.Column<decimal>(type: "numeric", nullable: true),
                    PriorFiscalYear_LongTermDebt = table.Column<decimal>(type: "numeric", nullable: true),
                    PriorFiscalYear_Revenue = table.Column<decimal>(type: "numeric", nullable: true),
                    PriorFiscalYear_CostOfGoodsSold = table.Column<decimal>(type: "numeric", nullable: true),
                    PriorFiscalYear_TaxesPaid = table.Column<decimal>(type: "numeric", nullable: true),
                    PriorFiscalYear_NetIncome = table.Column<decimal>(type: "numeric", nullable: true),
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

            // Notices from filers with no issuer cannot return to an owner-required table.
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
