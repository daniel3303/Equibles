using Equibles.Data;
using Equibles.Holdings.Data.Extensions;
using Equibles.Holdings.Data.Models;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Re-derives the stored rollups that carry a holding's value after that value changes in place.
/// </summary>
/// <remarks>
/// <para>
/// Two aggregates are written at import and never recomputed on read:
/// <c>InstitutionalFiling.TotalValue</c> (what the AUM surfaces rank on) and the per-quarter
/// <see cref="AumQuarterlySnapshot"/> (rebuilt by the drain worker, but only when its
/// <c>DirtyAt</c> is stamped). Any pass that changes stored <c>Value</c> figures — the repricing
/// lane, the filed-value fallback, the impossible-position repair — must route the affected
/// accessions and quarters through here, or the aggregate keeps advertising the old figure.
/// </para>
/// <para>
/// Idempotent and re-entrant: re-summing an already-correct filing writes nothing, and the dirty
/// stamp is an atomic insert-or-preserve-first-event upsert (the same lease-aware
/// semantics <c>Filings13FImportedConsumer</c> uses), so concurrent stampers converge.
/// </para>
/// </remarks>
internal static class HoldingsRollupRefresher
{
    /// <summary>A removed position, with the metadata that places it in a filing's rollup.</summary>
    internal sealed record WithdrawnPosition(
        string AccessionNumber,
        Guid InstitutionalHolderId,
        DateOnly FilingDate,
        DateOnly ReportDate,
        bool IsAmendment,
        FilingType FilingType,
        long Value
    );

    // Each accession's re-sum scans every position of that filing (hundreds to thousands of
    // rows), so a caller handing over a whole repair cycle's accessions in one statement turns
    // the GROUP BY into a multi-million-row aggregate. Batching keeps each statement inside
    // ordinary query cost while staying one logical pass.
    private const int AccessionBatchSize = 500;

    internal static async Task Refresh(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyCollection<string> accessionNumbers,
        IReadOnlyCollection<DateOnly> reportDates,
        CancellationToken cancellationToken
    )
    {
        await RealignFilingTotals(dbContext, accessionNumbers, cancellationToken);
        await MarkAumSnapshotsDirty(dbContext, reportDates, cancellationToken);
    }

    /// <summary>
    /// Re-sums <c>InstitutionalFiling.TotalValue</c> for the given accessions, adding the report
    /// date of every filing whose total moved to <paramref name="changedQuarters"/> when given.
    /// </summary>
    internal static async Task<int> RealignFilingTotals(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken,
        ISet<DateOnly> changedQuarters = null
    )
    {
        var accessions = accessionNumbers.Where(a => a != null).Distinct().ToList();
        if (accessions.Count == 0)
        {
            return 0;
        }

        var realigned = 0;
        foreach (var batch in accessions.Chunk(AccessionBatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var totals = await dbContext
                .Set<InstitutionalHolding>()
                .Where(h => batch.Contains(h.AccessionNumber))
                .GroupBy(h => h.AccessionNumber)
                .Select(g => new { AccessionNumber = g.Key, TotalValue = g.Sum(h => h.Value) })
                .ToListAsync(cancellationToken);

            var totalByAccession = totals.ToDictionary(t => t.AccessionNumber, t => t.TotalValue);

            var filings = await dbContext
                .Set<InstitutionalFiling>()
                .Where(f => batch.Contains(f.AccessionNumber))
                .ToListAsync(cancellationToken);

            var batchRealigned = 0;
            foreach (var filing in filings)
            {
                if (
                    totalByAccession.TryGetValue(filing.AccessionNumber, out var total)
                    && filing.TotalValue != total
                )
                {
                    filing.TotalValue = total;
                    changedQuarters?.Add(filing.ReportDate);
                    batchRealigned++;
                }
            }

            if (batchRealigned > 0)
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            realigned += batchRealigned;
        }

        return realigned;
    }

    /// <summary>
    /// Takes removed positions out of their filings' rollups, and removes a rollup whose filing has
    /// no position left, as an import does. Subtracted in place rather than re-summed: the caller
    /// holds issuer locks, and re-reading thousands of whole filings would hold them for minutes.
    /// </summary>
    /// <remarks>
    /// A filing whose positions disagree on their metadata is rolled up from its largest variant
    /// alone (<c>SummarizeFilings</c>), so only a position of the variant the rollup carries is
    /// subtracted. When a removal makes another variant the largest, the rollup keeps the old one
    /// until the book's next import.
    /// </remarks>
    internal static async Task WithdrawFromFilings(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyCollection<WithdrawnPosition> removed,
        CancellationToken cancellationToken
    )
    {
        var variants = removed
            .Where(position => position.AccessionNumber != null)
            .GroupBy(position => position with { Value = 0 })
            .ToList();
        if (variants.Count == 0)
            return;
        var accessions = variants.Select(variant => variant.Key.AccessionNumber).ToArray();
        var holders = variants.Select(variant => variant.Key.InstitutionalHolderId).ToArray();
        var filed = variants.Select(variant => variant.Key.FilingDate).ToArray();
        var reported = variants.Select(variant => variant.Key.ReportDate).ToArray();
        var amendments = variants.Select(variant => variant.Key.IsAmendment).ToArray();
        var types = variants.Select(variant => (int)variant.Key.FilingType).ToArray();
        var positions = variants.Select(variant => variant.Count()).ToArray();
        var values = variants.Select(variant => variant.Sum(position => position.Value)).ToArray();
        // In accession order, the order an import's flush locks the same rows in.
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT "Id" FROM "InstitutionalFiling" WHERE "AccessionNumber" = ANY ({accessions})
            ORDER BY "AccessionNumber" COLLATE "C" FOR UPDATE
            """,
            cancellationToken
        );
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE "InstitutionalFiling" AS f
            SET "PositionCount" = greatest(f."PositionCount" - gone.positions, 0),
                "TotalValue" = greatest(f."TotalValue" - gone.value, 0)
            FROM unnest({accessions}::text[], {holders}::uuid[], {filed}::date[],
                        {reported}::date[], {amendments}::boolean[], {types}::int[],
                        {positions}::int[], {values}::bigint[])
                 AS gone(accession, holder, filed, reported, amendment, type, positions, value)
            WHERE f."AccessionNumber" = gone.accession
              AND f."InstitutionalHolderId" = gone.holder
              AND f."FilingDate" = gone.filed
              AND f."ReportDate" = gone.reported
              AND f."IsAmendment" = gone.amendment
              AND f."FilingType" = gone.type
            """,
            cancellationToken
        );
        await dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            DELETE FROM "InstitutionalFiling" AS f
            WHERE f."AccessionNumber" = ANY ({accessions})
              AND NOT EXISTS (
                  SELECT 1 FROM "InstitutionalHolding" AS h
                  WHERE h."AccessionNumber" = f."AccessionNumber")
            """,
            cancellationToken
        );
    }

    // The dates among the given ones that are Form 13F quarters: a quarter has 13F positions
    // or an empty 13F restatement. Positions are probed per date (one index seek each); the
    // small filing table answers the restatement side in one query.
    internal static async Task<HashSet<DateOnly>> Filter13FReportDates(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyCollection<DateOnly> reportDates,
        CancellationToken cancellationToken
    )
    {
        var quarters = new HashSet<DateOnly>();
        if (reportDates.Count == 0)
        {
            return quarters;
        }
        foreach (var reportDate in reportDates)
        {
            var hasPositions = await dbContext
                .Set<InstitutionalHolding>()
                .AnyAsync(
                    h => h.ReportDate == reportDate && h.FilingType == FilingType.Form13F,
                    cancellationToken
                );
            if (hasPositions)
            {
                quarters.Add(reportDate);
            }
        }
        var restated = await dbContext
            .Set<InstitutionalFiling>()
            .Zero13FRestatements()
            .Where(f => reportDates.Contains(f.ReportDate))
            .Select(f => f.ReportDate)
            .Distinct()
            .ToListAsync(cancellationToken);
        quarters.UnionWith(restated);
        return quarters;
    }

    internal static async Task<bool> Is13FReportDate(
        EquiblesFinancialDbContext dbContext,
        DateOnly reportDate,
        CancellationToken cancellationToken
    ) => (await Filter13FReportDates(dbContext, [reportDate], cancellationToken)).Count > 0;

    /// <summary>
    /// Stamps the quarters' AUM snapshots and their immediate successors dirty so the drain
    /// worker rebuilds both the changed current values and the successor comparisons that embed
    /// them as prior-quarter values.
    /// </summary>
    internal static async Task MarkAumSnapshotsDirty(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyCollection<DateOnly> reportDates,
        CancellationToken cancellationToken
    )
    {
        // The snapshot table is one bounded row per 13F quarter. Resolve the immediate successor
        // from that spine once, then stamp the union so a repaired prior-quarter value cannot
        // leave StockQuarterlyActivity's embedded comparison permanently stale.
        var snapshotDates = await dbContext
            .Set<AumQuarterlySnapshot>()
            .OrderBy(snapshot => snapshot.ReportDate)
            .Select(snapshot => snapshot.ReportDate)
            .ToListAsync(cancellationToken);
        // A date without a snapshot gains one only when it is a Form 13F quarter; a Schedule
        // 13D/G event date a repair passes would otherwise gain a stub the drain rebuilds for
        // nothing.
        var distinctDates = reportDates.Distinct().ToList();
        var quarters13F = await Filter13FReportDates(
            dbContext,
            distinctDates.Where(date => !snapshotDates.Contains(date)).ToList(),
            cancellationToken
        );
        var changedQuarters = distinctDates
            .Where(date => snapshotDates.Contains(date) || quarters13F.Contains(date))
            .ToList();
        if (changedQuarters.Count == 0)
        {
            return;
        }
        var quarters = changedQuarters.ToHashSet();
        foreach (var changed in changedQuarters)
        {
            var successor = snapshotDates.FirstOrDefault(date => date > changed);
            if (successor != default)
            {
                quarters.Add(successor);
            }
        }
        var now = DateTime.UtcNow;
        var stubs = quarters
            .Select(reportDate => new AumQuarterlySnapshot
            {
                ReportDate = reportDate,
                TotalValue = 0L,
                FilerCount = 0,
                PositionCount = 0,
                StockCount = 0,
                FilingCount = 0,
                ComputedAt = now,
                DirtyAt = now,
            })
            .ToArray();

        // The InMemory test provider gets a plain load-modify-save equivalent — the atomic upsert
        // below is Postgres-specific and its semantics are already pinned on the real backend by
        // the Filings13FImportedConsumer tests.
        if (!dbContext.Database.IsRelational())
        {
            var existingRows = await dbContext
                .Set<AumQuarterlySnapshot>()
                .Where(s => quarters.Contains(s.ReportDate))
                .ToListAsync(cancellationToken);
            var existingByDate = existingRows.ToDictionary(s => s.ReportDate);
            foreach (var stub in stubs)
            {
                if (existingByDate.TryGetValue(stub.ReportDate, out var existing))
                {
                    if (existing.DirtyAt == null || existing.DirtyAt > now)
                    {
                        existing.DirtyAt = now;
                    }
                }
                else
                {
                    dbContext.Set<AumQuarterlySnapshot>().Add(stub);
                }
            }
            await dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        await dbContext
            .Set<AumQuarterlySnapshot>()
            .UpsertRange(stubs)
            .On(s => s.ReportDate)
            .WhenMatched(
                (existing, incoming) =>
                    new AumQuarterlySnapshot
                    {
                        DirtyAt =
                            existing.DirtyAt == null || existing.DirtyAt > incoming.DirtyAt
                                ? incoming.DirtyAt
                                : existing.DirtyAt,
                    }
            )
            .RunAsync(cancellationToken);
    }
}
