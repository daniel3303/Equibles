using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

/// <summary>Reads the recorded fund starts, for the imports' guard and the pass alike.</summary>
public static class FundSymbolStarts
{
    /// <summary>
    /// The standing starts an enabled refresh has recorded as owing the dates they refuse. One confirmed
    /// while the setting was off refuses nothing until then: no record would return its dates.
    /// </summary>
    public static async Task<List<EquityListingFundSymbolStart>> LoadActing(
        DbContext dbContext,
        CancellationToken cancellationToken
    ) => (await LoadStanding(dbContext, cancellationToken)).Where(IsRecorded).ToList();

    /// <summary>Whether the dates before the start are recorded as owed, so it may refuse them.</summary>
    public static bool IsRecorded(EquityListingFundSymbolStart start) =>
        start.OwedBefore == start.StartsOn;

    /// <summary>The starts a later refresh confirmed and no number's settlement dates contradict.</summary>
    public static async Task<List<EquityListingFundSymbolStart>> LoadStanding(
        DbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var confirmed = await dbContext
            .Set<EquityListingFundSymbolStart>()
            .AsNoTracking()
            .Where(start => start.ConfirmedAt != null)
            .ToListAsync(cancellationToken);
        var spans = await LoadSpans(dbContext, confirmed, cancellationToken);
        return confirmed
            .Where(start =>
                !FundSymbolStartRule.IsContradicted(
                    start.StartsOn,
                    spans[TickerNormalizer.ArchiveSymbol(start.Ticker)]
                )
            )
            .ToList();
    }

    /// <summary>Every span of the starts' symbols, keyed as <see cref="FailToDeliverCusipSpan.Symbol"/>.</summary>
    public static async Task<ILookup<string, FailToDeliverCusipSpan>> LoadSpans(
        DbContext dbContext,
        IEnumerable<EquityListingFundSymbolStart> starts,
        CancellationToken cancellationToken
    )
    {
        var symbols = starts
            .Select(start => TickerNormalizer.ArchiveSymbol(start.Ticker))
            .Distinct()
            .ToList();
        return (
            await dbContext
                .Set<FailToDeliverCusipSpan>()
                .AsNoTracking()
                .Where(span => symbols.Contains(span.Symbol))
                .ToListAsync(cancellationToken)
        ).ToLookup(span => span.Symbol, StringComparer.Ordinal);
    }
}
