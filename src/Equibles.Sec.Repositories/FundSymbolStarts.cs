using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

/// <summary>Reads the recorded fund starts that may act, for the imports' guard and the pass alike.</summary>
public static class FundSymbolStarts
{
    /// <summary>The starts a later refresh confirmed and no number's settlement dates contradict.</summary>
    public static async Task<List<EquityListingFundSymbolStart>> LoadActing(
        DbContext dbContext,
        CancellationToken cancellationToken
    )
    {
        var confirmed = await dbContext
            .Set<EquityListingFundSymbolStart>()
            .AsNoTracking()
            .Where(start => start.ConfirmedAt != null)
            .ToListAsync(cancellationToken);
        if (confirmed.Count == 0)
            return confirmed;
        var symbols = confirmed
            .Select(start => TickerNormalizer.ArchiveSymbol(start.Ticker))
            .Distinct()
            .ToList();
        var spans = (
            await dbContext
                .Set<FailToDeliverCusipSpan>()
                .AsNoTracking()
                .Where(span => symbols.Contains(span.Symbol))
                .ToListAsync(cancellationToken)
        ).ToLookup(span => span.Symbol, StringComparer.Ordinal);
        return confirmed
            .Where(start =>
                !FundSymbolStartRule.IsContradicted(
                    start.StartsOn,
                    spans[TickerNormalizer.ArchiveSymbol(start.Ticker)]
                )
            )
            .ToList();
    }
}
