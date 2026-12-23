using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Identity;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.BusinessLogic;

/// <summary>
/// From which settlement date a foreign company's US over-the-counter line may take, and serve, the
/// FINRA rows of its symbol. FINRA names a line by symbol alone and an earlier holder of the symbol
/// leaves no trace in its file, so the SEC fails archive answers: the line starts on the first day
/// the CUSIP its ISIN carries settled under the symbol. The importer, its gap requests and every
/// reader ask here, and nothing stores the answer: when the line's identifier changes, the rows
/// before its new start stop being served, though they are kept.
/// </summary>
[Service]
public class OverTheCounterLineStarts
{
    private readonly EquityListingRepository _listings;
    private readonly FailToDeliverCusipSpanRepository _spans;

    public OverTheCounterLineStarts(
        EquityListingRepository listings,
        FailToDeliverCusipSpanRepository spans
    )
    {
        _listings = listings;
        _spans = spans;
    }

    /// <summary>
    /// The start of each of the given listings that is such a line, or of every line when none are
    /// given. A listing the answer leaves out may take no row.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, DateOnly>> Load(
        CancellationToken cancellationToken,
        params Guid[] listingIds
    )
    {
        var codes = EquityMarketCatalog.UsOverTheCounterCodes;
        var lines = (
            await _listings
                .GetAll()
                .AsNoTracking()
                .Where(listing =>
                    codes.Contains(listing.MarketIdentifierCode)
                    && listing.Ticker != null
                    && listing.Security.Isin != null
                    && (listingIds.Length == 0 || listingIds.Contains(listing.Id))
                )
                .Select(listing => new
                {
                    listing.Id,
                    listing.Ticker,
                    listing.Security.Isin,
                })
                .ToListAsync(cancellationToken)
        )
            .Select(line =>
                (
                    line.Id,
                    Symbol: FailToDeliverCusipSpan.SymbolKey(line.Ticker),
                    Cusip: InternationalSecurityIdentifiers.EmbeddedCusip(line.Isin)
                )
            )
            .Where(line => line.Cusip != null)
            .ToList();
        var symbols = lines.Select(line => line.Symbol).Distinct().ToList();
        var settled = (
            await _spans
                .GetAll()
                .AsNoTracking()
                .Where(span => symbols.Contains(span.Symbol))
                .ToListAsync(cancellationToken)
        ).ToLookup(span => span.Symbol, StringComparer.Ordinal);

        var starts = new Dictionary<Guid, DateOnly>();
        foreach (var line in lines)
        {
            if (Start(line.Cusip, settled[line.Symbol].ToList()) is { } start)
                starts[line.Id] = start;
        }
        return starts;
    }

    /// <summary>
    /// The first date of a CUSIP among the spans of its symbol, or null for none. A span holds only a
    /// first and a last day, so it proves no unbroken stretch: while another CUSIP still settled under
    /// the symbol the rows are nobody's, and where the other settled as late as this one the symbol
    /// may name it still.
    /// </summary>
    public static DateOnly? Start(string cusip, IReadOnlyCollection<FailToDeliverCusipSpan> spans)
    {
        var own = spans.SingleOrDefault(span => span.Cusip == cusip);
        if (own == null)
            return null;
        var othersLast = spans.Where(span => span != own).Max(span => (DateOnly?)span.LastSettledOn);
        if (othersLast is not { } last || last < own.FirstSettledOn)
            return own.FirstSettledOn;
        return last >= own.LastSettledOn ? null : last.AddDays(1);
    }
}
