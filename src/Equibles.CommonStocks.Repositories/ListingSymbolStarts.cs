using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Repositories;

/// <summary>
/// The recorded <see cref="EquityListingSymbolStart"/>,
/// <see cref="EquityListingFundSymbolStart"/> and <see cref="EquityListingCompanySymbolStart"/>
/// boundaries, applied to a symbol map built from today's tickers: on a date before a listing's start,
/// its symbol named another security.
/// </summary>
public sealed class ListingSymbolStarts
{
    public static readonly ListingSymbolStarts None = new([]);

    private readonly Dictionary<Guid, (string Ticker, DateOnly StartsOn)[]> _starts;

    /// <summary>Merges every kind of start; a date must satisfy each one a listing has.</summary>
    /// <param name="starts">Starts resting on another issuer's cover pages.</param>
    /// <param name="fundStarts">Starts resting on a fund listing's own first trading day.</param>
    /// <param name="companyStarts">Starts resting on a closed company's last number, as they act.</param>
    public ListingSymbolStarts(
        IEnumerable<EquityListingSymbolStart> starts,
        IEnumerable<EquityListingFundSymbolStart> fundStarts = null,
        IEnumerable<(Guid EquityListingId, string Ticker, DateOnly StartsOn)> companyStarts = null
    )
    {
        _starts = starts
            .Select(start => (start.EquityListingId, start.Ticker, start.StartsOn))
            .Concat(
                (fundStarts ?? []).Select(start =>
                    (start.EquityListingId, start.Ticker, start.StartsOn)
                )
            )
            .Concat(companyStarts ?? [])
            .Where(start => TickerNormalizer.NormalizeIdentity(start.Ticker) != null)
            .GroupBy(start => start.EquityListingId)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .Select(start =>
                            (TickerNormalizer.NormalizeIdentity(start.Ticker), start.StartsOn)
                        )
                        .ToArray()
            );
    }

    public bool IsEmpty => _starts.Count == 0;

    public bool Admits(EquityListingReference listing, DateOnly date) => !(date < StartOf(listing));

    /// <summary>
    /// The first date the listing's symbol names it, or null when no start is recorded for it.
    /// </summary>
    public DateOnly? StartOf(EquityListingReference listing)
    {
        if (!_starts.TryGetValue(listing.EquityListingId, out var starts))
            return null;
        var ticker = TickerNormalizer.NormalizeIdentity(listing.ListedTicker);
        return starts
            .Where(start => start.Ticker == ticker)
            .Max(start => (DateOnly?)start.StartsOn);
    }

    /// <summary>
    /// The map without the listings whose symbol named another security on <paramref name="date"/>;
    /// the same instance when none does.
    /// </summary>
    public Dictionary<string, EquityListingReference> Admitted(
        Dictionary<string, EquityListingReference> map,
        DateOnly date
    )
    {
        if (IsEmpty || map.Values.All(listing => Admits(listing, date)))
            return map;
        return map.Where(entry => Admits(entry.Value, date))
            .ToDictionary(entry => entry.Key, entry => entry.Value, map.Comparer);
    }
}
