using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <inheritdoc />
    public partial class GuardStock13FQuarterSummaryBooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("SET LOCAL lock_timeout = '5s';");
            migrationBuilder.AddColumn<DateTime>(
                name: "AttemptedAt",
                table: "Stock13FQuarterSummary",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsOversized",
                table: "Stock13FQuarterSummary",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "TriggerGeneration",
                table: "Stock13FQuarterSummary",
                type: "text",
                nullable: true);

            migrationBuilder.Sql(
                """
                ALTER TABLE "InstitutionalHolding" ENABLE ALWAYS TRIGGER "HolderListChange_InstitutionalHoldingInsert";
                ALTER TABLE "InstitutionalHolding" ENABLE ALWAYS TRIGGER "HolderListChange_InstitutionalHoldingUpdate";
                ALTER TABLE "InstitutionalHolding" ENABLE ALWAYS TRIGGER "HolderListChange_InstitutionalHoldingDelete";
                ALTER TABLE "InstitutionalHolding" ENABLE ALWAYS TRIGGER "HolderListChange_InstitutionalHoldingTruncate";

                -- Existing books have no generation. Enforce the array layout on new books
                -- without scanning or rewriting the previous table.
                ALTER TABLE "Stock13FQuarterSummary" ADD CONSTRAINT "CK_Stock13FQuarterSummary_BookFormat"
                    CHECK ("TriggerGeneration" IS NULL OR (
                        CASE WHEN "Holders" IS NOT NULL AND "ListedTickers" IS NOT NULL
                            AND "Shares" IS NOT NULL AND "Values" IS NOT NULL AND "Unvalued" IS NOT NULL
                            AND "FilingDates" IS NOT NULL AND "Accessions" IS NOT NULL
                            AND coalesce(array_ndims("Holders"), 1) = 1 AND coalesce(array_lower("Holders", 1), 1) = 1
                            AND coalesce(array_ndims("ListedTickers"), 1) = 1 AND coalesce(array_lower("ListedTickers", 1), 1) = 1
                            AND coalesce(array_ndims("Shares"), 1) = 1 AND coalesce(array_lower("Shares", 1), 1) = 1
                            AND coalesce(array_ndims("Values"), 1) = 1 AND coalesce(array_lower("Values", 1), 1) = 1
                            AND coalesce(array_ndims("Unvalued"), 1) = 1 AND coalesce(array_lower("Unvalued", 1), 1) = 1
                            AND coalesce(array_ndims("FilingDates"), 1) = 1 AND coalesce(array_lower("FilingDates", 1), 1) = 1
                            AND coalesce(array_ndims("Accessions"), 1) = 1 AND coalesce(array_lower("Accessions", 1), 1) = 1
                        THEN cardinality("Holders") <= 16000
                            AND cardinality("Holders") = cardinality("ListedTickers")
                            AND cardinality("Holders") = cardinality("Shares")
                            AND cardinality("Holders") = cardinality("Values")
                            AND cardinality("Holders") = cardinality("Unvalued")
                            AND cardinality("Holders") = cardinality("FilingDates")
                            AND cardinality("Holders") = cardinality("Accessions")
                            AND array_position("Holders", NULL) IS NULL
                            AND array_position("Shares", NULL) IS NULL
                            AND array_position("Values", NULL) IS NULL
                            AND array_position("Unvalued", NULL) IS NULL
                            AND array_position("FilingDates", NULL) IS NULL
                        ELSE false END
                    )) NOT VALID;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                SET LOCAL lock_timeout = '5s';

                ALTER TABLE "InstitutionalHolding" ENABLE TRIGGER "HolderListChange_InstitutionalHoldingInsert";
                ALTER TABLE "InstitutionalHolding" ENABLE TRIGGER "HolderListChange_InstitutionalHoldingUpdate";
                ALTER TABLE "InstitutionalHolding" ENABLE TRIGGER "HolderListChange_InstitutionalHoldingDelete";
                ALTER TABLE "InstitutionalHolding" ENABLE TRIGGER "HolderListChange_InstitutionalHoldingTruncate";
                ALTER TABLE "Stock13FQuarterSummary" DROP CONSTRAINT "CK_Stock13FQuarterSummary_BookFormat";
                """);

            migrationBuilder.DropColumn(
                name: "AttemptedAt",
                table: "Stock13FQuarterSummary");

            migrationBuilder.DropColumn(
                name: "IsOversized",
                table: "Stock13FQuarterSummary");

            migrationBuilder.DropColumn(
                name: "TriggerGeneration",
                table: "Stock13FQuarterSummary");
        }
    }
}
