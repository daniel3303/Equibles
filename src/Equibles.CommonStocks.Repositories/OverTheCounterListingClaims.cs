using Equibles.CommonStocks.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories;

/// <summary>
/// The active, verified US over-the-counter lines of companies whose home line another market
/// holds (<see cref="EquityMarketCatalog.UsOverTheCounterCodes"/>), each by its exact symbol, for a
/// source that reports them beside the SEC directory's listings. They stay apart from the US ticker
/// maps on purpose: those maps' readers take a listing's company for an SEC filer, and the
/// short-volume universe hash is built from them.
/// </summary>
public sealed class OverTheCounterListingClaims
{
    private readonly Dictionary<string, EquityListingReference> _lines;

    // The withdrawn US listings that carried a claimed symbol, by that symbol.
    private readonly ILookup<string, Guid> _formerHolders;

    private OverTheCounterListingClaims(
        Dictionary<string, EquityListingReference> lines,
        ILookup<string, Guid> formerHolders
    )
    {
        _lines = lines;
        _formerHolders = formerHolders;
    }

    public IReadOnlyDictionary<string, EquityListingReference> Lines => _lines;

    /// <summary>
    /// Every claim no active US listing contests. A symbol an active US listing holds under its
    /// stored, dashed or compressed class spelling names that listing, even one a ticker map left
    /// out as ambiguous, and a symbol two of these lines share names neither.
    /// </summary>
    /// <param name="tickersToSync">The symbols to keep, or none for all; contests read every US listing.</param>
    public static async Task<OverTheCounterListingClaims> Build(
        EquityListingRepository listings,
        IReadOnlyCollection<string> tickersToSync,
        CancellationToken cancellationToken
    )
    {
        var codes = EquityMarketCatalog.UsOverTheCounterCodes;
        var candidates = await listings
            .GetAll()
            .AsNoTracking()
            .Where(listing =>
                listing.Active
                && listing.IdentityState == EquityIdentityState.Verified
                && codes.Contains(listing.MarketIdentifierCode)
                && listing.Ticker != null
                && listing.Ticker != ""
            )
            .Select(listing => new EquityListingReference(
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.Ticker
            ))
            .ToListAsync(cancellationToken);
        var held = (
            await listings
                .GetActiveUsListings()
                .Where(listing => listing.Ticker != null && listing.Ticker != "")
                .Select(listing => listing.Ticker)
                .ToListAsync(cancellationToken)
        )
            .SelectMany(Spellings)
            .ToHashSet(StringComparer.Ordinal);
        var requested =
            tickersToSync?.Count > 0 ? tickersToSync.ToHashSet(StringComparer.Ordinal) : null;
        var lines = candidates
            .GroupBy(line => line.ListedTicker, StringComparer.Ordinal)
            .Where(group =>
                group.Count() == 1
                && !Spellings(group.Key).Any(held.Contains)
                && (requested == null || requested.Contains(group.Key))
            )
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);

        var symbols = lines.Keys.ToList();
        var formerHolders = await listings
            .GetAll()
            .AsNoTracking()
            .Where(listing =>
                !listing.Active
                && listing.MarketCountryCode == "US"
                && symbols.Contains(listing.Ticker)
            )
            .Select(listing => new { listing.Ticker, listing.Id })
            .ToListAsync(cancellationToken);
        return new OverTheCounterListingClaims(
            lines,
            formerHolders.ToLookup(row => row.Ticker, row => row.Id, StringComparer.Ordinal)
        );
    }

    /// <summary>
    /// The lines that may take the date's rows. A line gives way on a date before its start, on one a
    /// recorded former-symbol span gives its symbol to another listing, and on one a withdrawn US
    /// listing of the symbol already holds a row for, so one record never files under two listings.
    /// </summary>
    /// <param name="starts">The first date each line may take rows from; a line without one takes none.</param>
    /// <param name="stored">The listings that hold a row for the date.</param>
    public Dictionary<string, EquityListingReference> Admitted(
        DateOnly date,
        IReadOnlyDictionary<Guid, DateOnly> starts,
        ListingFormerSymbols formerSymbols,
        IReadOnlySet<Guid> stored
    ) =>
        _lines
            .Where(line =>
                starts.TryGetValue(line.Value.EquityListingId, out var start)
                && start <= date
                && !formerSymbols.Covers(line.Key, date)
                && !_formerHolders[line.Key].Any(stored.Contains)
            )
            .ToDictionary(line => line.Key, line => line.Value, StringComparer.Ordinal);

    private static IEnumerable<string> Spellings(string ticker)
    {
        yield return ticker;
        yield return ticker.Replace('.', '-');
        yield return ticker.Replace(".", "").Replace("-", "");
    }
}
