using Equibles.Data;
using Equibles.Holdings.Data.Extensions;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class HoldingsImportFailureRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<HoldingsImportFailure>(dbContext)
{
    internal static readonly TimeSpan Tier1Age = TimeSpan.FromHours(24);
    internal static readonly TimeSpan Tier2Age = TimeSpan.FromDays(7);
    internal static readonly TimeSpan Tier3Age = TimeSpan.FromDays(30);

    internal static readonly TimeSpan Tier0Delay = TimeSpan.FromHours(6);
    internal static readonly TimeSpan Tier1Delay = TimeSpan.FromHours(24);
    internal static readonly TimeSpan Tier2Delay = TimeSpan.FromHours(72);
    internal static readonly TimeSpan Tier3Delay = TimeSpan.FromDays(7);

    // Deterministic, lengthen-only jitter in [1.0, 1.10] derived solely from the CIK's canonical
    // digits (never string.GetHashCode()), spreading retries without shortening any backoff tier.
    internal static double CikJitterMultiplier(string cik)
    {
        const uint offsetBasis = 2166136261u;
        const uint prime = 16777619u;
        var hash = offsetBasis;
        var digits = (cik ?? string.Empty).TrimStart('0');
        var sawDigit = false;
        foreach (var ch in digits)
        {
            if (ch is < '0' or > '9')
                continue;
            sawDigit = true;
            hash ^= (uint)(ch - '0');
            hash *= prime;
        }
        if (!sawDigit)
            return 1.0;
        var basisPoints = hash % 1001u;
        return 1.0 + basisPoints / 10000.0;
    }

    internal static TimeSpan ComputeBackoffDelay(TimeSpan episodeAge, string cik)
    {
        var baseDelay =
            episodeAge >= Tier3Age ? Tier3Delay
            : episodeAge >= Tier2Age ? Tier2Delay
            : episodeAge >= Tier1Age ? Tier1Delay
            : Tier0Delay;
        return TimeSpan.FromSeconds(baseDelay.TotalSeconds * CikJitterMultiplier(cik));
    }

    private static (double Tier0, double Tier1, double Tier2, double Tier3) BackoffTierSeconds(
        string cik
    )
    {
        var multiplier = CikJitterMultiplier(cik);
        return (
            Tier0Delay.TotalSeconds * multiplier,
            Tier1Delay.TotalSeconds * multiplier,
            Tier2Delay.TotalSeconds * multiplier,
            Tier3Delay.TotalSeconds * multiplier
        );
    }

    // Return the version written by this statement. A separate read could observe a concurrent rescan.
    public async Task<DateTime> Record(
        string accession,
        string cik,
        DateOnly filed,
        DateOnly? reportDate,
        HoldingsImportFailureReason reason,
        CancellationToken cancellationToken
    )
    {
        var (tier0, tier1, tier2, tier3) = BackoffTierSeconds(cik);
        var versions = await DbContext
            .Database.SqlQuery<DateTime>(
                $"""
                INSERT INTO "HoldingsImportFailure"
                  ("AccessionNumber", "Cik", "FilingDate", "ReportDate", "Reason", "Attempts",
                   "FirstFailedAt", "LastAttemptAt", "NextAttemptAt", "ResolvedAt")
                VALUES ({accession}, {cik}, {filed}, {reportDate}, {(int)reason}, 1,
                        clock_timestamp(), clock_timestamp(), clock_timestamp(), NULL)
                ON CONFLICT ("AccessionNumber") DO UPDATE SET
                  "Reason" = EXCLUDED."Reason",
                  "ReportDate" = COALESCE(EXCLUDED."ReportDate", "HoldingsImportFailure"."ReportDate"),
                  "Attempts" = "HoldingsImportFailure"."Attempts" + 1,
                  "FirstFailedAt" = CASE
                    WHEN "HoldingsImportFailure"."ResolvedAt" IS NOT NULL THEN clock_timestamp()
                    ELSE "HoldingsImportFailure"."FirstFailedAt"
                  END,
                  "LastAttemptAt" = clock_timestamp(),
                  "NextAttemptAt" = CASE
                    WHEN "HoldingsImportFailure"."ResolvedAt" IS NOT NULL THEN
                      clock_timestamp() + make_interval(secs => {tier0})
                    ELSE GREATEST(
                      "HoldingsImportFailure"."NextAttemptAt",
                      clock_timestamp() + CASE
                        WHEN clock_timestamp() - "HoldingsImportFailure"."FirstFailedAt" >= interval '30 days' THEN make_interval(secs => {tier3})
                        WHEN clock_timestamp() - "HoldingsImportFailure"."FirstFailedAt" >= interval '7 days' THEN make_interval(secs => {tier2})
                        WHEN clock_timestamp() - "HoldingsImportFailure"."FirstFailedAt" >= interval '24 hours' THEN make_interval(secs => {tier1})
                        ELSE make_interval(secs => {tier0})
                      END
                    )
                  END,
                  "ResolvedAt" = NULL
                RETURNING "LastAttemptAt" AS "Value"
                """
            )
            .ToListAsync(cancellationToken);
        return versions.Single();
    }

    // Reasons that close a row without a holdings write; any other reason on a resolved row means
    // the filing's holdings were written.
    private static readonly int[] ClosedWithoutWrite =
    [
        (int)HoldingsImportFailureReason.SourceWithdrawn,
        (int)HoldingsImportFailureReason.NoTrackedPositions,
        (int)HoldingsImportFailureReason.ConfidentialTreatment,
        (int)HoldingsImportFailureReason.OutsideHistoryWindow,
        (int)HoldingsImportFailureReason.SupersededByRestatement,
    ];

    /// <summary>
    /// The unresolved filings whose rows are not stored yet. A stored filing awaiting its ordered
    /// replay is left out: it delays nothing a reader can see.
    /// </summary>
    /// <summary>
    /// The filings closed as withholding their positions that have no confidential-treatment
    /// report recorded.
    /// </summary>
    public IQueryable<HoldingsImportFailure> GetConfidentialClosuresWithoutReport() =>
        GetAll()
            .Where(row =>
                row.Reason == HoldingsImportFailureReason.ConfidentialTreatment
                && !DbContext
                    .Set<Form13FConfidentialFiling>()
                    .Any(report => report.AccessionNumber == row.AccessionNumber)
            );

    /// <summary>
    /// Restates as <see cref="HoldingsImportFailureReason.StoredReplay"/> every pending recovery
    /// whose filing is stored. A release that did not tell the two apart queued them alike, and
    /// such a backlog would keep deferring the sweep and counting against coverage.
    /// </summary>
    public Task<int> RestateStoredReplays(CancellationToken cancellationToken) =>
        GetAll()
            .Where(row =>
                row.ResolvedAt == null
                && row.Reason == HoldingsImportFailureReason.PendingRecovery
                && (
                    DbContext
                        .Set<InstitutionalHolding>()
                        .Any(holding =>
                            holding.AccessionNumber == row.AccessionNumber
                            && holding.FilingType == FilingType.Form13F
                        )
                    || DbContext
                        .Set<InstitutionalFiling>()
                        .Zero13FRestatements()
                        .Any(filing => filing.AccessionNumber == row.AccessionNumber)
                )
            )
            .ExecuteUpdateAsync(
                update =>
                    update.SetProperty(row => row.Reason, HoldingsImportFailureReason.StoredReplay),
                cancellationToken
            );

    public IQueryable<HoldingsLateRecoveryFiling> GetLateRecoveries() =>
        DbContext.Set<HoldingsLateRecoveryFiling>();

    public IQueryable<HoldingsImportFailure> GetWithheld() =>
        GetAll()
            .Where(row =>
                row.ResolvedAt == null && row.Reason != HoldingsImportFailureReason.StoredReplay
            );

    /// <summary>
    /// <see cref="GetWithheld"/> without the filings a CUSIP rescan queued: they owe positions of
    /// that request's issuers alone. A queued filing that then failed carries the reason of that
    /// failure and counts for every issuer again.
    /// </summary>
    public IQueryable<HoldingsImportFailure> GetWithheldBeyondRescans() =>
        GetWithheld()
            .Where(row =>
                row.Reason != HoldingsImportFailureReason.PendingRecovery
                || (
                    !DbContext
                        .Set<HoldingsRescanFiling>()
                        .Any(link => link.AccessionNumber == row.AccessionNumber)
                    && !DbContext
                        .Set<HoldingsLateRecoveryFiling>()
                        .Any(link => link.AccessionNumber == row.AccessionNumber)
                )
            );

    // Discovery is not an import attempt and must not postpone an existing retry. A reopened row
    // drops the reason it closed under, which a later write would otherwise contradict. Returns 1
    // when the filing was queued or reopened, 0 when it was already waiting.
    public Task<int> EnqueueRecovery(
        string accession,
        string cik,
        DateOnly filed,
        CancellationToken cancellationToken,
        bool supersedesActiveAttempt = false,
        HoldingsImportFailureReason reason = HoldingsImportFailureReason.PendingRecovery
    ) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "HoldingsImportFailure"
              ("AccessionNumber", "Cik", "FilingDate", "Reason", "Attempts",
               "FirstFailedAt", "LastAttemptAt", "NextAttemptAt", "ResolvedAt")
            VALUES ({accession}, {cik}, {filed}, {(int)reason}, 0,
                    clock_timestamp(), clock_timestamp(), clock_timestamp(), NULL)
            ON CONFLICT ("AccessionNumber") DO UPDATE SET
              "ResolvedAt" = NULL,
              "FirstFailedAt" = CASE WHEN "HoldingsImportFailure"."ResolvedAt" IS NOT NULL
                THEN clock_timestamp()
                ELSE "HoldingsImportFailure"."FirstFailedAt" END,
              "LastAttemptAt" = clock_timestamp(),
              "NextAttemptAt" = clock_timestamp(),
              "Reason" = CASE WHEN "HoldingsImportFailure"."ResolvedAt" IS NOT NULL
                THEN {(int)reason}
                ELSE "HoldingsImportFailure"."Reason" END
            WHERE "HoldingsImportFailure"."ResolvedAt" IS NOT NULL OR {supersedesActiveAttempt}
            """,
            cancellationToken
        );

    // The caller holds the issuer lock and owns the transaction. An existing real failure
    // keeps its reason and therefore its ordinary coverage warning.
    public async Task EnqueueLate(
        Guid issuerId,
        string accession,
        string cik,
        DateOnly filed,
        CancellationToken token
    )
    {
        if (!HasActiveTransaction())
            throw new InvalidOperationException("Late recovery requires the issuer transaction.");
        await EnqueueRecovery(
            accession,
            cik,
            filed,
            token,
            supersedesActiveAttempt: true,
            reason: HoldingsImportFailureReason.StoredReplay
        );
        await DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "HoldingsLateRecoveryFiling" ("EquityIssuerId", "AccessionNumber")
            VALUES ({issuerId}, {accession}) ON CONFLICT DO NOTHING
            """,
            token
        );
    }

    // A reason restates why the row closed without an import (a withdrawn filing); null keeps it.
    // The filing's rescan rows go in the same statement: one left behind would count again for its
    // old request when another cause reopens the filing.
    public Task Resolve(
        string accession,
        CancellationToken cancellationToken,
        DateTime? attemptedBefore = null,
        HoldingsImportFailureReason? reason = null
    ) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            WITH resolved AS (
                UPDATE "HoldingsImportFailure"
                SET "ResolvedAt" = {DateTime.UtcNow},
                    "Reason" = COALESCE({(int?)reason}::integer, "Reason")
                WHERE "AccessionNumber" = {accession} AND "ResolvedAt" IS NULL
                  AND ({attemptedBefore}::timestamptz IS NULL OR "LastAttemptAt" <= {attemptedBefore})
                RETURNING "AccessionNumber"
            ), cleared AS (
                DELETE FROM "HoldingsLateRecoveryFiling" AS link USING resolved
                WHERE link."AccessionNumber" = resolved."AccessionNumber"
            )
            DELETE FROM "HoldingsRescanFiling" AS link
            USING resolved
            WHERE link."AccessionNumber" = resolved."AccessionNumber"
            """,
            cancellationToken
        );

    /// <summary>
    /// Restates a resolved row after another import of its filing (a realtime replay or a
    /// recovery tail): under the source proof when that import stored nothing, otherwise no longer
    /// under a reason that says nothing was stored.
    /// </summary>
    public Task RestateResolved(
        string accession,
        HoldingsImportFailureReason? closedWithoutRows,
        CancellationToken cancellationToken
    ) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "HoldingsImportFailure"
            SET "Reason" = {(int)(closedWithoutRows ?? HoldingsImportFailureReason.PendingRecovery)}
            WHERE "AccessionNumber" = {accession} AND "ResolvedAt" IS NOT NULL
              AND ({closedWithoutRows.HasValue} OR "Reason" = ANY({ClosedWithoutWrite}))
            """,
            cancellationToken
        );

    // Brings forward the filer's rows first queued since <paramref name="discoveredSince"/>.
    // Intentionally exempt from the never-shorten backoff guard for short listing-lag retries.
    public Task<int> RetrySoon(
        string cik,
        DateTime discoveredSince,
        DateTime nextAttemptAt,
        CancellationToken cancellationToken
    ) =>
        GetAll()
            .Where(row =>
                row.Cik == cik && row.ResolvedAt == null && row.FirstFailedAt >= discoveredSince
            )
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.NextAttemptAt, nextAttemptAt),
                cancellationToken
            );

    public Task Defer(string cik, DateTime attemptedAt, CancellationToken cancellationToken)
    {
        var (tier0, tier1, tier2, tier3) = BackoffTierSeconds(cik);
        return DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "HoldingsImportFailure"
            SET "NextAttemptAt" = GREATEST(
              "NextAttemptAt",
              {attemptedAt} + CASE
                WHEN {attemptedAt} - "FirstFailedAt" >= interval '30 days' THEN make_interval(secs => {tier3})
                WHEN {attemptedAt} - "FirstFailedAt" >= interval '7 days' THEN make_interval(secs => {tier2})
                WHEN {attemptedAt} - "FirstFailedAt" >= interval '24 hours' THEN make_interval(secs => {tier1})
                ELSE make_interval(secs => {tier0})
              END
            )
            WHERE "Cik" = {cik}
              AND "ResolvedAt" IS NULL
              AND "NextAttemptAt" <= {attemptedAt}
            """,
            cancellationToken
        );
    }
}
