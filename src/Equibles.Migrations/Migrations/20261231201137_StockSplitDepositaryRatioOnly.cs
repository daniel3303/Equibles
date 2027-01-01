using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class StockSplitDepositaryRatioOnly : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "DepositaryRatioOnly",
                table: "StockSplit",
                type: "boolean",
                nullable: true);

            migrationBuilder.Sql(ReportedRatioTrigger);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(JudgedClosesTrigger);

            migrationBuilder.DropColumn(
                name: "DepositaryRatioOnly",
                table: "StockSplit");
        }

        // A revised split is another event: what the issuer's report gave the old ratio to says nothing of it.
        private const string ReportedRatioTrigger = """
        CREATE OR REPLACE FUNCTION public."InvalidateRevisedStockSplitAdjustment"()
         RETURNS trigger
         LANGUAGE plpgsql
        AS $function$
        BEGIN
            IF ROW(
                OLD."EquityIssuerId",
                OLD."PriceSeriesTicker",
                OLD."EffectiveDate",
                OLD."Numerator",
                OLD."Denominator",
                OLD."Source"
            ) IS DISTINCT FROM ROW(
                NEW."EquityIssuerId",
                NEW."PriceSeriesTicker",
                NEW."EffectiveDate",
                NEW."Numerator",
                NEW."Denominator",
                NEW."Source"
            ) THEN
                NEW."PriceAdjustmentAppliedTime" := NULL;
            END IF;
            IF ROW(
                OLD."EquityIssuerId",
                OLD."EffectiveDate",
                OLD."Numerator",
                OLD."Denominator",
                OLD."Source"
            ) IS DISTINCT FROM ROW(
                NEW."EquityIssuerId",
                NEW."EffectiveDate",
                NEW."Numerator",
                NEW."Denominator",
                NEW."Source"
            ) THEN
                NEW."ShareCountEvidence" := NULL;
                NEW."ShareCountEvidenceAsOf" := NULL;
                NEW."ShareCountEvidenceTime" := NULL;
                NEW."PerShareEvidence" := NULL;
                NEW."PerShareEvidenceAsOf" := NULL;
                NEW."PerShareEvidenceTime" := NULL;
                NEW."DepositaryRatioOnly" := NULL;
            END IF;
            IF ROW(
                OLD."EquityIssuerId",
                OLD."EquityListingId",
                OLD."PriceSeriesTicker",
                OLD."EffectiveDate",
                OLD."Numerator",
                OLD."Denominator",
                OLD."Source"
            ) IS DISTINCT FROM ROW(
                NEW."EquityIssuerId",
                NEW."EquityListingId",
                NEW."PriceSeriesTicker",
                NEW."EffectiveDate",
                NEW."Numerator",
                NEW."Denominator",
                NEW."Source"
            ) OR (OLD."PriceAdjustmentAppliedTime" IS NOT NULL AND NEW."PriceAdjustmentAppliedTime" IS NULL) THEN
                NEW."PriceHistoryEvidence" := NULL;
                NEW."PriceHistoryEvidenceFrom" := NULL;
                NEW."PriceHistoryEvidenceTo" := NULL;
                NEW."PriceHistoryEvidenceTime" := NULL;
            END IF;
            RETURN NEW;
        END;
        $function$;
        """;

        private const string JudgedClosesTrigger = """
        CREATE OR REPLACE FUNCTION public."InvalidateRevisedStockSplitAdjustment"()
         RETURNS trigger
         LANGUAGE plpgsql
        AS $function$
        BEGIN
            IF ROW(
                OLD."EquityIssuerId",
                OLD."PriceSeriesTicker",
                OLD."EffectiveDate",
                OLD."Numerator",
                OLD."Denominator",
                OLD."Source"
            ) IS DISTINCT FROM ROW(
                NEW."EquityIssuerId",
                NEW."PriceSeriesTicker",
                NEW."EffectiveDate",
                NEW."Numerator",
                NEW."Denominator",
                NEW."Source"
            ) THEN
                NEW."PriceAdjustmentAppliedTime" := NULL;
            END IF;
            IF ROW(
                OLD."EquityIssuerId",
                OLD."EffectiveDate",
                OLD."Numerator",
                OLD."Denominator",
                OLD."Source"
            ) IS DISTINCT FROM ROW(
                NEW."EquityIssuerId",
                NEW."EffectiveDate",
                NEW."Numerator",
                NEW."Denominator",
                NEW."Source"
            ) THEN
                NEW."ShareCountEvidence" := NULL;
                NEW."ShareCountEvidenceAsOf" := NULL;
                NEW."ShareCountEvidenceTime" := NULL;
                NEW."PerShareEvidence" := NULL;
                NEW."PerShareEvidenceAsOf" := NULL;
                NEW."PerShareEvidenceTime" := NULL;
            END IF;
            IF ROW(
                OLD."EquityIssuerId",
                OLD."EquityListingId",
                OLD."PriceSeriesTicker",
                OLD."EffectiveDate",
                OLD."Numerator",
                OLD."Denominator",
                OLD."Source"
            ) IS DISTINCT FROM ROW(
                NEW."EquityIssuerId",
                NEW."EquityListingId",
                NEW."PriceSeriesTicker",
                NEW."EffectiveDate",
                NEW."Numerator",
                NEW."Denominator",
                NEW."Source"
            ) OR (OLD."PriceAdjustmentAppliedTime" IS NOT NULL AND NEW."PriceAdjustmentAppliedTime" IS NULL) THEN
                NEW."PriceHistoryEvidence" := NULL;
                NEW."PriceHistoryEvidenceFrom" := NULL;
                NEW."PriceHistoryEvidenceTo" := NULL;
                NEW."PriceHistoryEvidenceTime" := NULL;
            END IF;
            RETURN NEW;
        END;
        $function$;
        """;
    }
}
