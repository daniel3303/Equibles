using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class StoreChartFeedSource : Migration
    {
        // Stored chart-feed sources move to their new name; a row the old release stores under the legacy name during the
        // rollout still reads as the chart feed. The split trigger reads a changed Source as a revised event and clears its
        // price stamp and share-count verdict, so it first compares the two names as one source, which a later release
        // reverts once no row keeps the legacy name.
        // The model no longer maps BarsOverwroteYahoo, but the old release writes it, so the column stays until a later
        // release drops it, with a default that lets this release insert partitions without it. That release wrote only the
        // old counter on partitions it settled before reading the new one, so the new counter takes the old one's value
        // wherever they differ. The default comes last, since altering the table holds its lock to the end of the migration.
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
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
                """
            );
            migrationBuilder.Sql(
                "UPDATE \"CashDividend\" SET \"Source\" = 'ChartFeed' WHERE \"Source\" = 'Yahoo';");
            migrationBuilder.Sql(
                "UPDATE \"StockSplit\" SET \"Source\" = 'ChartFeed' WHERE \"Source\" = 'Yahoo';");
            migrationBuilder.Sql(
                "UPDATE \"DelayedTradeImportPartition\" SET \"BarsOverwroteFeedBar\" = \"BarsOverwroteYahoo\" WHERE \"BarsOverwroteFeedBar\" <> \"BarsOverwroteYahoo\";");
            migrationBuilder.Sql(
                "ALTER TABLE \"DelayedTradeImportPartition\" ALTER COLUMN \"BarsOverwroteYahoo\" SET DEFAULT 0;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "UPDATE \"DelayedTradeImportPartition\" SET \"BarsOverwroteYahoo\" = \"BarsOverwroteFeedBar\" WHERE \"BarsOverwroteYahoo\" <> \"BarsOverwroteFeedBar\";");
            migrationBuilder.Sql(
                "ALTER TABLE \"DelayedTradeImportPartition\" ALTER COLUMN \"BarsOverwroteYahoo\" DROP DEFAULT;");
            migrationBuilder.Sql(
                "UPDATE \"StockSplit\" SET \"Source\" = 'Yahoo' WHERE \"Source\" = 'ChartFeed';");
            migrationBuilder.Sql(
                "UPDATE \"CashDividend\" SET \"Source\" = 'Yahoo' WHERE \"Source\" = 'ChartFeed';");
            migrationBuilder.Sql(
                """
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
                """
            );
        }
    }
}
