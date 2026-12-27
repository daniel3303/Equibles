using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class StockSplitPriceHistoryEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PriceHistoryEvidence",
                table: "StockSplit",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "PriceHistoryEvidenceFrom",
                table: "StockSplit",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PriceHistoryEvidenceTime",
                table: "StockSplit",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "PriceHistoryEvidenceTo",
                table: "StockSplit",
                type: "date",
                nullable: true);

            migrationBuilder.Sql(JudgedClosesTriggers);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER "TR_StockSplit_ClearPriceHistoryEvidence" ON public."StockSplit";
                DROP FUNCTION public."ClearStockSplitPriceHistoryEvidence"();
                """);
            migrationBuilder.Sql(FilingVerdictsTrigger);

            migrationBuilder.DropColumn(
                name: "PriceHistoryEvidence",
                table: "StockSplit");

            migrationBuilder.DropColumn(
                name: "PriceHistoryEvidenceFrom",
                table: "StockSplit");

            migrationBuilder.DropColumn(
                name: "PriceHistoryEvidenceTime",
                table: "StockSplit");

            migrationBuilder.DropColumn(
                name: "PriceHistoryEvidenceTo",
                table: "StockSplit");
        }

        // What each split's closes prove holds for the splits as they were recorded: a revised split loses its own
        // verdict, and so does every other split of the listing whose judged days the revised one touches.
        private const string JudgedClosesTriggers = """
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

        CREATE FUNCTION public."ClearStockSplitPriceHistoryEvidence"()
         RETURNS trigger
         LANGUAGE plpgsql
        AS $function$
        BEGIN
            IF TG_OP = 'UPDATE' AND ROW(
                OLD."EquityListingId",
                OLD."EffectiveDate",
                OLD."Numerator",
                OLD."Denominator"
            ) IS NOT DISTINCT FROM ROW(
                NEW."EquityListingId",
                NEW."EffectiveDate",
                NEW."Numerator",
                NEW."Denominator"
            ) THEN
                RETURN NULL;
            END IF;
            IF TG_OP <> 'INSERT' THEN
                UPDATE public."StockSplit"
                SET "PriceHistoryEvidence" = NULL,
                    "PriceHistoryEvidenceFrom" = NULL,
                    "PriceHistoryEvidenceTo" = NULL,
                    "PriceHistoryEvidenceTime" = NULL
                WHERE "EquityListingId" = OLD."EquityListingId"
                  AND "Id" <> OLD."Id"
                  AND "PriceHistoryEvidenceTime" IS NOT NULL
                  AND OLD."EffectiveDate" BETWEEN "PriceHistoryEvidenceFrom" AND "PriceHistoryEvidenceTo";
            END IF;
            IF TG_OP <> 'DELETE' THEN
                UPDATE public."StockSplit"
                SET "PriceHistoryEvidence" = NULL,
                    "PriceHistoryEvidenceFrom" = NULL,
                    "PriceHistoryEvidenceTo" = NULL,
                    "PriceHistoryEvidenceTime" = NULL
                WHERE "EquityListingId" = NEW."EquityListingId"
                  AND "Id" <> NEW."Id"
                  AND "PriceHistoryEvidenceTime" IS NOT NULL
                  AND NEW."EffectiveDate" BETWEEN "PriceHistoryEvidenceFrom" AND "PriceHistoryEvidenceTo";
            END IF;
            RETURN NULL;
        END;
        $function$;

        CREATE TRIGGER "TR_StockSplit_ClearPriceHistoryEvidence"
        AFTER INSERT OR UPDATE OR DELETE ON public."StockSplit" FOR EACH ROW
        EXECUTE FUNCTION public."ClearStockSplitPriceHistoryEvidence"();
        """;

        private const string FilingVerdictsTrigger = """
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
            RETURN NEW;
        END;
        $function$;
        """;
    }
}
