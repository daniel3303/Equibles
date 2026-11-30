using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class EsefPerShareCurrencyReplay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Once: European reports that stored a per-share figure in a currency none of their money facts
            // uses go back below the facts floor, so facts version 14 reads them again under PerShareCurrency.
            // The probe reads each report's own filed facts through the partial issuer-and-accession index, since
            // an update runs without parallel workers and a scan of the whole fact table takes many minutes.
            migrationBuilder.Sql(
                """
                UPDATE "Document" d SET "XbrlFactsVersion" = 0, "XbrlFactsAttempts" = 0
                WHERE d."DocumentType" IN ('EsefAnnualReport', 'EsefReport')
                  AND EXISTS (
                    SELECT 1 FROM "FinancialFact" f
                    WHERE f."EquityIssuerId" = d."EquityIssuerId"
                      AND f."AccessionNumber" = d."AccessionNumber"
                      AND f."Source" = 1
                      AND f."DimensionsKey" = ''
                      AND f."Unit" LIKE '%/shares'
                      AND NOT EXISTS (
                        SELECT 1 FROM "FinancialFact" m
                        WHERE m."EquityIssuerId" = d."EquityIssuerId"
                          AND m."AccessionNumber" = d."AccessionNumber"
                          AND m."Source" = 1
                          AND m."DimensionsKey" = ''
                          AND m."Unit" || '/shares' = f."Unit"
                      )
                  );
                """
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
