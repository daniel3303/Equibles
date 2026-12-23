using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class SplitPerShareEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PerShareEvidence",
                table: "StockSplit",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "PerShareEvidenceAsOf",
                table: "StockSplit",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PerShareEvidenceTime",
                table: "StockSplit",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql(BothVerdictsTrigger);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ShareCountVerdictTrigger);

            migrationBuilder.DropColumn(
                name: "PerShareEvidence",
                table: "StockSplit");

            migrationBuilder.DropColumn(
                name: "PerShareEvidenceAsOf",
                table: "StockSplit");

            migrationBuilder.DropColumn(
                name: "PerShareEvidenceTime",
                table: "StockSplit");
        }

        // A revised event definition invalidates both verdicts, for every writer; the reconciler judges
        // the new definition on its next pass.
        private const string BothVerdictsTrigger = """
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

        private const string ShareCountVerdictTrigger = """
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
