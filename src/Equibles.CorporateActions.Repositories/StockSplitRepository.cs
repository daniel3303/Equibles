using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Data.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CorporateActions.Repositories;

public class StockSplitRepository : BaseRepository<StockSplit>
{
    public StockSplitRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    // Detached read models still need the recorded listing's current symbol and venue.
    public override IQueryable<StockSplit> GetAll() =>
        base.GetAll().Include(split => split.Listing);

    public IQueryable<StockSplit> GetByStock(Guid commonStockId)
    {
        return GetAll().Where(s => s.EquityIssuerId == commonStockId);
    }

    public IQueryable<StockSplit> GetByListing(Guid listingId) =>
        GetAll().Where(row => row.EquityListingId == listingId);

    /// <summary>
    /// The stock's splits already effective as of <paramref name="asOf"/> — the set every
    /// read-time restatement must use. Split rows are captured at announcement, ahead of their
    /// effective date, so restating a historical series with the unfiltered set scales it by a
    /// split that has not happened yet, for the whole announcement window. <see cref="GetByStock"/>
    /// remains for writers (capture/reconciliation), which do need the announced rows.
    /// </summary>
    public IQueryable<StockSplit> GetEffectiveByStock(Guid commonStockId, DateOnly asOf)
    {
        return GetByStock(commonStockId).Where(s => s.EffectiveDate <= asOf);
    }

    /// <summary>
    /// Batch companion to <see cref="GetEffectiveByStock"/> for callers that restate many
    /// stocks with one query: every split already effective as of <paramref name="asOf"/>,
    /// across all stocks. Compose the stock filter on top.
    /// </summary>
    public IQueryable<StockSplit> GetEffective(DateOnly asOf)
    {
        return GetAll().Where(s => s.EffectiveDate <= asOf);
    }

    /// <summary>
    /// Records share-count evidence only while the row still carries the event that was judged; a
    /// revision in between leaves the row for the next pass.
    /// </summary>
    public Task<int> SetShareCountEvidence(
        StockSplit judged,
        StockSplitShareCountEvidence? evidence,
        DateOnly? asOf,
        DateTime time,
        CancellationToken cancellationToken
    ) =>
        StillAsJudged(judged)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(split => split.ShareCountEvidence, evidence)
                        .SetProperty(split => split.ShareCountEvidenceAsOf, asOf)
                        .SetProperty(
                            split => split.ShareCountEvidenceTime,
                            evidence == null ? null : time
                        ),
                cancellationToken
            );

    /// <summary>
    /// Records per-share evidence under the same guard as <see cref="SetShareCountEvidence"/>.
    /// </summary>
    public Task<int> SetPerShareEvidence(
        StockSplit judged,
        StockSplitPerShareEvidence? evidence,
        DateOnly? asOf,
        DateTime time,
        CancellationToken cancellationToken
    ) =>
        StillAsJudged(judged)
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(split => split.PerShareEvidence, evidence)
                        .SetProperty(split => split.PerShareEvidenceAsOf, asOf)
                        .SetProperty(
                            split => split.PerShareEvidenceTime,
                            evidence == null ? null : time
                        ),
                cancellationToken
            );

    /// <summary>
    /// Records what the issuer's report gives the ratio to, under the same guard as <see cref="SetShareCountEvidence"/>.
    /// </summary>
    public Task<int> SetDepositaryRatioOnly(
        StockSplit judged,
        bool? depositaryRatioOnly,
        CancellationToken cancellationToken
    ) =>
        StillAsJudged(judged)
            .ExecuteUpdateAsync(
                setters =>
                    setters.SetProperty(split => split.DepositaryRatioOnly, depositaryRatioOnly),
                cancellationToken
            );

    private IQueryable<StockSplit> StillAsJudged(StockSplit judged) =>
        base.GetAll()
            .Where(split =>
                split.Id == judged.Id
                && split.EffectiveDate == judged.EffectiveDate
                && split.Numerator == judged.Numerator
                && split.Denominator == judged.Denominator
                && split.Source == judged.Source
            );

    public IQueryable<StockSplit> GetPendingPriceAdjustment()
    {
        // SQL-translatable mirror of StockSplit.IsPriceAdjustmentApplied: a marker written on or
        // before the effective date came from the old worker, which could stamp a future split.
        return GetAll()
            .Where(split =>
                split.PriceAdjustmentAppliedTime == null
                || DateOnly.FromDateTime(split.PriceAdjustmentAppliedTime.Value)
                    <= split.EffectiveDate
            );
    }

    /// <summary>
    /// Loads and locks the selected split rows until the caller's current transaction completes.
    /// This serializes reconciliation stamping with a retiring worker that does not lock the
    /// parent stock before revising an already-selected split.
    /// </summary>
    public async Task<List<StockSplit>> GetForUpdate(
        IEnumerable<Guid> stockSplitIds,
        CancellationToken cancellationToken = default
    )
    {
        var ids = stockSplitIds.Distinct().ToArray();
        if (ids.Length == 0)
            return [];

        if (!DbContext.Database.IsRelational())
        {
            return await GetAll()
                .Where(split => ids.Contains(split.Id))
                .ToListAsync(cancellationToken);
        }

        if (DbContext.Database.CurrentTransaction == null)
            throw new InvalidOperationException("GetForUpdate requires an active transaction.");

        return await GetDbSet()
            .FromSqlInterpolated(
                $"""SELECT * FROM "StockSplit" WHERE "Id" = ANY({ids}) FOR UPDATE"""
            )
            .ToListAsync(cancellationToken);
    }
}
