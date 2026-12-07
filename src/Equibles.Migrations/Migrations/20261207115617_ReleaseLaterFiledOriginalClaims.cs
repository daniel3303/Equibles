using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Equibles.Migrations.Migrations
{
    /// <summary>
    /// Finite correction: an amendment never supersedes a filing submitted after it, yet the
    /// pairing window let a 4/A claim a later Form 4 and delete that filing's trades, leaving
    /// only its ingest marker. Releases every such claim and drops the claimed filing's remaining
    /// rows, so the issuer's filing sync, which re-lists its history every reconciliation, reads
    /// the filing from EDGAR again under the guard that now refuses the claim. Completion query:
    /// no row's <c>SupersededAccessionNumber</c> names a filing whose stored <c>FilingDate</c> is
    /// later than its own. Retired once production has none and only writers carrying the
    /// filed-on bound in <c>InsiderTransactionRepository.GetOriginalCandidates</c> are deployed.
    /// </summary>
    public partial class ReleaseLaterFiledOriginalClaims : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                SET LOCAL lock_timeout = '5s';

                CREATE TEMP TABLE "LaterFiledOriginalClaim" ON COMMIT DROP AS
                SELECT DISTINCT amendment."AccessionNumber" AS "AmendmentAccession",
                                amendment."SupersededAccessionNumber" AS "OriginalAccession"
                FROM "InsiderTransaction" amendment
                WHERE amendment."SupersededAccessionNumber" IS NOT NULL
                  AND EXISTS (
                    SELECT 1 FROM "InsiderTransaction" original
                    WHERE original."AccessionNumber" = amendment."SupersededAccessionNumber"
                      AND original."FilingDate" > amendment."FilingDate"
                  );

                UPDATE "InsiderTransaction" amendment
                SET "SupersededAccessionNumber" = NULL
                FROM "LaterFiledOriginalClaim" claim
                WHERE amendment."AccessionNumber" = claim."AmendmentAccession"
                  AND amendment."SupersededAccessionNumber" = claim."OriginalAccession";

                DELETE FROM "InsiderTransaction" original
                USING "LaterFiledOriginalClaim" claim
                WHERE original."AccessionNumber" = claim."OriginalAccession";
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The released claims were wrong and the dropped filings are read again from EDGAR.
        }
    }
}
