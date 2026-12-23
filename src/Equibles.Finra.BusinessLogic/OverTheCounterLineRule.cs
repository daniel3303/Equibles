using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Identity;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Finra.BusinessLogic.Models;
using Equibles.Finra.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.BusinessLogic;

/// <summary>
/// Which FINRA rows belong to a foreign company's US over-the-counter line
/// (<see cref="EquityMarketCatalog.UsOverTheCounterCodes"/>). FINRA names a line by symbol alone, so
/// a record is the line's only while no other listing claims the symbol. The importer, its gap
/// requests and every reader ask here, and nothing stores the answer: when today's listings give the
/// symbol to another one, the line's rows stop being served, though they are kept.
/// </summary>
[Service]
public class OverTheCounterLineRule
{
    private readonly EquityListingRepository _listings;
    private readonly FailToDeliverCusipSpanRepository _spans;
    private readonly ShortInterestRepository _interest;

    public OverTheCounterLineRule(
        EquityListingRepository listings,
        FailToDeliverCusipSpanRepository spans,
        ShortInterestRepository interest
    )
    {
        _listings = listings;
        _spans = spans;
        _interest = interest;
    }

    /// <summary>
    /// The given listings that are such lines, or every line when none are given. A line claims
    /// nothing while an active US listing or another line holds its symbol under any spelling; a
    /// withdrawn line keeps its history, and gives way to every other line of its symbol.
    /// </summary>
    public async Task<OverTheCounterLines> Load(
        CancellationToken cancellationToken,
        params Guid[] listingIds
    )
    {
        var codes = EquityMarketCatalog.UsOverTheCounterCodes;
        var lines = await _listings
            .GetAll()
            .AsNoTracking()
            .Where(listing =>
                codes.Contains(listing.MarketIdentifierCode)
                && (listingIds.Length == 0 || listingIds.Contains(listing.Id))
            )
            .Select(listing => new
            {
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.Ticker,
                listing.Active,
                listing.IdentityState,
                listing.Security.Isin,
            })
            .ToListAsync(cancellationToken);
        var known = lines.Select(line => line.Id).ToHashSet();
        var candidates = lines
            .Where(line =>
                line.IdentityState == EquityIdentityState.Verified
                && !string.IsNullOrEmpty(line.Ticker)
                && line.Isin != null
            )
            .ToList();
        if (candidates.Count == 0)
            return new OverTheCounterLines(known, []);

        var spellings = candidates.Select(line => Compressed(line.Ticker)).Distinct().ToList();
        var holders = await _listings
            .GetAll()
            .AsNoTracking()
            .Where(listing =>
                (
                    listing.MarketCountryCode == "US"
                    || (
                        codes.Contains(listing.MarketIdentifierCode)
                        && listing.IdentityState == EquityIdentityState.Verified
                    )
                )
                && listing.Ticker != null
                && spellings.Contains(listing.Ticker.Replace(".", "").Replace("-", ""))
            )
            .Select(listing => new
            {
                listing.Id,
                listing.Ticker,
                listing.Active,
                IsUs = listing.MarketCountryCode == "US",
            })
            .ToListAsync(cancellationToken);
        var usHolders = holders.Where(holder => holder.IsUs).ToLookup(h => Compressed(h.Ticker));
        var sharing = holders.Where(holder => !holder.IsUs).ToLookup(h => Compressed(h.Ticker));
        var formerSymbols = (
            await _listings
                .GetFormerSymbols()
                .AsNoTracking()
                .Where(span => spellings.Contains(span.Ticker.Replace(".", "").Replace("-", "")))
                .ToListAsync(cancellationToken)
        ).ToLookup(span => Compressed(span.Ticker));
        var filed = await LoadFiled(
            holders.Where(holder => holder.IsUs && !holder.Active).Select(holder => holder.Id),
            cancellationToken
        );
        var symbols = candidates.ConvertAll(line => TickerNormalizer.ArchiveSymbol(line.Ticker));
        var settled = (
            await _spans
                .GetAll()
                .AsNoTracking()
                .Where(span => symbols.Contains(span.Symbol))
                .ToListAsync(cancellationToken)
        ).ToLookup(span => span.Symbol, StringComparer.Ordinal);

        var claims = new List<OverTheCounterLine>();
        foreach (var line in candidates)
        {
            var spelling = Compressed(line.Ticker);
            var contested =
                usHolders[spelling].Any(holder => holder.Active)
                || sharing[spelling]
                    .Any(other => other.Id != line.Id && (other.Active || !line.Active));
            var cusip = InternationalSecurityIdentifiers.EmbeddedCusip(line.Isin);
            if (contested || cusip == null)
                continue;
            var spans = settled[TickerNormalizer.ArchiveSymbol(line.Ticker)].ToList();
            if (Start(cusip, spans) is not { } start)
                continue;
            claims.Add(
                new OverTheCounterLine(
                    new EquityListingReference(line.Id, line.EquityIssuerId, line.Ticker),
                    line.Active,
                    start,
                    formerSymbols[spelling]
                        .Where(span => span.EquityListingId != line.Id)
                        .Select(span => (span.HeldFrom, span.HeldThrough))
                        .ToList(),
                    usHolders[spelling].SelectMany(holder => filed[holder.Id]).ToHashSet()
                )
            );
        }
        return new OverTheCounterLines(known, claims);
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
        var othersLast = spans
            .Where(span => span != own)
            .Max(span => (DateOnly?)span.LastSettledOn);
        if (othersLast is not { } last || last < own.FirstSettledOn)
            return own.FirstSettledOn;
        return last >= own.LastSettledOn ? null : last.AddDays(1);
    }

    // The settlements each withdrawn US listing holds a row for.
    private async Task<ILookup<Guid, DateOnly>> LoadFiled(
        IEnumerable<Guid> withdrawn,
        CancellationToken cancellationToken
    )
    {
        var ids = withdrawn.ToList();
        var rows =
            ids.Count == 0
                ? []
                : await _interest
                    .GetAll()
                    .Where(row => ids.Contains(row.EquityListingId))
                    .Select(row => new { row.EquityListingId, row.SettlementDate })
                    .ToListAsync(cancellationToken);
        return rows.ToLookup(row => row.EquityListingId, row => row.SettlementDate);
    }

    // FINRA writes a class share with a dash, a dot or neither, so two tickers may name one record
    // exactly when they agree without separators. Casing is never folded: it is identity at FINRA.
    private static string Compressed(string ticker) => ticker.Replace(".", "").Replace("-", "");
}
