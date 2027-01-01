using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.HostedService.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>Reads what a listing's own starts say about rows another rule would move to it.</summary>
internal sealed class DestinationStartsReader(
    DbContext dbContext,
    ListingSymbolStartDeriver symbolStarts
)
{
    /// <summary>
    /// The listing's fund start and its cover-page starts, each as the pass or the refresh that owns it
    /// would find it now.
    /// </summary>
    public async Task<DestinationStarts> Load(
        Guid listingId,
        string ticker,
        IReadOnlyCollection<FailToDeliverCusipSpan> spans,
        CancellationToken cancellationToken
    )
    {
        var live = await ReusedSymbolClaims
            .QueryFundFirstTradingDays(dbContext)
            .SingleOrDefaultAsync(
                day => day.EquityListingId == listingId && day.Ticker == ticker,
                cancellationToken
            );
        var fundStart = await dbContext
            .Set<EquityListingFundSymbolStart>()
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.EquityListingId == listingId && row.Ticker == ticker,
                cancellationToken
            );
        if (IsUndecided(live?.FirstTradedOn, fundStart))
            return new DestinationStarts(IsUndecided: true);
        var recorded = (
            await dbContext
                .Set<EquityListingSymbolStart>()
                .AsNoTracking()
                .Where(row => row.EquityListingId == listingId)
                .ToListAsync(cancellationToken)
        ).ToDictionary(row => (row.EquityListingId, row.Ticker));
        var derived = await symbolStarts.Derive(
            recorded
                .Where(entry =>
                    entry.Value.EvidenceSource == ListingSymbolStartService.EvidenceSource
                )
                .ToDictionary(),
            listingId,
            cancellationToken
        );
        return Judge(ticker, live?.FirstTradedOn, fundStart, spans, recorded, derived);
    }

    /// <summary>
    /// The same for many delisted listings at once. No cover page or stored row changes the start of a
    /// listing that is retired, so neither is read.
    /// </summary>
    public async Task<Dictionary<Guid, DestinationStarts>> LoadClosed(
        IReadOnlyDictionary<
            Guid,
            (string Ticker, IReadOnlyCollection<FailToDeliverCusipSpan> Spans)
        > closed,
        CancellationToken cancellationToken
    )
    {
        if (closed.Count == 0)
            return [];
        var listingIds = closed.Keys.ToList();
        var live = await ReusedSymbolClaims
            .QueryFundFirstTradingDays(dbContext)
            .Where(day => listingIds.Contains(day.EquityListingId))
            .ToDictionaryAsync(
                day => (day.EquityListingId, day.Ticker),
                day => (DateOnly?)day.FirstTradedOn,
                cancellationToken
            );
        var fundStarts = await dbContext
            .Set<EquityListingFundSymbolStart>()
            .AsNoTracking()
            .Where(row => listingIds.Contains(row.EquityListingId))
            .ToDictionaryAsync(row => (row.EquityListingId, row.Ticker), cancellationToken);
        var recorded = (
            await dbContext
                .Set<EquityListingSymbolStart>()
                .AsNoTracking()
                .Where(row => listingIds.Contains(row.EquityListingId))
                .ToListAsync(cancellationToken)
        ).ToLookup(row => row.EquityListingId);

        return closed.ToDictionary(
            entry => entry.Key,
            entry =>
            {
                var key = (entry.Key, entry.Value.Ticker);
                var own = recorded[entry.Key]
                    .ToDictionary(row => (row.EquityListingId, row.Ticker));
                var supported = ListingSymbolStartDeriver.WhileRetired(
                    own.Where(start =>
                            start.Value.EvidenceSource == ListingSymbolStartService.EvidenceSource
                        )
                        .ToDictionary(),
                    key.Key,
                    key.Ticker
                );
                return Judge(
                    entry.Value.Ticker,
                    live.GetValueOrDefault(key),
                    fundStarts.GetValueOrDefault(key),
                    entry.Value.Spans,
                    own,
                    supported == null ? [] : new() { [key] = supported }
                );
            }
        );
    }

    private static bool IsUndecided(
        DateOnly? firstTradedOn,
        EquityListingFundSymbolStart fundStart
    ) => firstTradedOn != fundStart?.FirstTradedOn || fundStart is { ConfirmedAt: null };

    private static DestinationStarts Judge(
        string ticker,
        DateOnly? firstTradedOn,
        EquityListingFundSymbolStart fundStart,
        IReadOnlyCollection<FailToDeliverCusipSpan> spans,
        Dictionary<(Guid, string), EquityListingSymbolStart> recorded,
        Dictionary<(Guid, string), ListingSymbolStartDeriver.DerivedStart> derived
    )
    {
        if (IsUndecided(firstTradedOn, fundStart))
            return new DestinationStarts(IsUndecided: true);
        // The symbol is the same, so the spans are too; a contradicted start refuses nothing.
        var admitsFrom =
            fundStart == null || FundSymbolStartRule.IsContradicted(fundStart.StartsOn, spans)
                ? (DateOnly?)null
                : fundStart.StartsOn;

        var identity = TickerNormalizer.NormalizeIdentity(ticker);
        DateOnly? undecidedBefore = null;
        foreach (
            var key in recorded
                .Keys.Union(derived.Keys)
                .Where(key => TickerNormalizer.NormalizeIdentity(key.Item2) == identity)
        )
        {
            var row = recorded.GetValueOrDefault(key);
            var supported = derived.GetValueOrDefault(key)?.Derivation.StartsOn;
            // One the next refresh would find unchanged holds, and so does one of another source.
            if (
                row != null
                && (
                    row.StartsOn == supported
                    || row.EvidenceSource != ListingSymbolStartService.EvidenceSource
                )
            )
                admitsFrom = Later(admitsFrom, row.StartsOn);
            else
                undecidedBefore = Later(Later(undecidedBefore, row?.StartsOn), supported);
        }
        return new DestinationStarts(AdmitsFrom: admitsFrom, UndecidedBefore: undecidedBefore);
    }

    private static DateOnly? Later(DateOnly? left, DateOnly? right) =>
        left == null || right > left ? right : left;
}
