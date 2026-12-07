using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class RetireLegacyChartFeedSource : Migration
    {
        // Rewrites the chart-feed rows an older release still stored under the legacy name during the last rollout, while
        // the split trigger compares both names as one source, so the rewrite keeps each split's price stamp and
        // share-count verdict; then the trigger compares the stored text again. It also drops the columns the earlier
        // releases stopped mapping: the old delayed-trade counter and the two chart-feed attempt stamps on EquityListing.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(NormalizedSplitTrigger);
            migrationBuilder.Sql(
                "UPDATE \"CashDividend\" SET \"Source\" = 'ChartFeed' WHERE \"Source\" = 'Yahoo';"
            );
            migrationBuilder.Sql(
                "UPDATE \"StockSplit\" SET \"Source\" = 'ChartFeed' WHERE \"Source\" = 'Yahoo';"
            );
            migrationBuilder.Sql(PlainSplitTrigger);
            migrationBuilder.Sql(
                "ALTER TABLE \"DelayedTradeImportPartition\" DROP COLUMN IF EXISTS \"BarsOverwroteYahoo\";"
            );
            migrationBuilder.Sql(
                "ALTER TABLE \"EquityListing\" DROP COLUMN IF EXISTS \"YahooEnrichmentAttemptedAt\", "
                    + "DROP COLUMN IF EXISTS \"YahooPriceSyncAttemptedAt\";"
            );
        }

        // The previous release reads either name, so the rows keep the new one.
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE \"EquityListing\" ADD COLUMN IF NOT EXISTS \"YahooEnrichmentAttemptedAt\" timestamp with time zone NULL, "
                    + "ADD COLUMN IF NOT EXISTS \"YahooPriceSyncAttemptedAt\" timestamp with time zone NULL;"
            );
            migrationBuilder.Sql(
                "ALTER TABLE \"DelayedTradeImportPartition\" ADD COLUMN IF NOT EXISTS \"BarsOverwroteYahoo\" integer NOT NULL DEFAULT 0;"
            );
            migrationBuilder.Sql(
                "UPDATE \"DelayedTradeImportPartition\" SET \"BarsOverwroteYahoo\" = \"BarsOverwroteFeedBar\";"
            );
            migrationBuilder.Sql(NormalizedSplitTrigger);
        }

        private const string NormalizedSplitTrigger = """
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
                CASE OLD."Source" WHEN 'Yahoo' THEN 'ChartFeed' ELSE OLD."Source" END
            ) IS DISTINCT FROM ROW(
                NEW."EquityIssuerId",
                NEW."PriceSeriesTicker",
                NEW."EffectiveDate",
                NEW."Numerator",
                NEW."Denominator",
                CASE NEW."Source" WHEN 'Yahoo' THEN 'ChartFeed' ELSE NEW."Source" END
            ) THEN
                NEW."PriceAdjustmentAppliedTime" := NULL;
            END IF;
            IF ROW(
                OLD."EquityIssuerId",
                OLD."EffectiveDate",
                OLD."Numerator",
                OLD."Denominator",
                CASE OLD."Source" WHEN 'Yahoo' THEN 'ChartFeed' ELSE OLD."Source" END
            ) IS DISTINCT FROM ROW(
                NEW."EquityIssuerId",
                NEW."EffectiveDate",
                NEW."Numerator",
                NEW."Denominator",
                CASE NEW."Source" WHEN 'Yahoo' THEN 'ChartFeed' ELSE NEW."Source" END
            ) THEN
                NEW."ShareCountEvidence" := NULL;
                NEW."ShareCountEvidenceAsOf" := NULL;
                NEW."ShareCountEvidenceTime" := NULL;
            END IF;
            RETURN NEW;
        END;
        $function$;
        """;

        private const string PlainSplitTrigger = """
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
            END IF;
            RETURN NEW;
        END;
        $function$;
        """;
    }
}
