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
        if (live?.FirstTradedOn != fundStart?.FirstTradedOn || fundStart is { ConfirmedAt: null })
            return new DestinationStarts(IsUndecided: true);
        // The symbol is the same, so the spans are too; a contradicted start refuses nothing.
        var admitsFrom =
            fundStart == null || FundSymbolStartRule.IsContradicted(fundStart.StartsOn, spans)
                ? (DateOnly?)null
                : fundStart.StartsOn;

        var identity = TickerNormalizer.NormalizeIdentity(ticker);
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
