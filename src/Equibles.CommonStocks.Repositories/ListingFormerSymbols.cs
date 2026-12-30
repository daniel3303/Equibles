using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Repositories;

/// <summary>
/// The recorded <see cref="EquityListingFormerSymbol"/> spans, applied to a symbol map built from
/// today's tickers: on a date within a span, the former symbol names its listing too.
/// </summary>
public sealed class ListingFormerSymbols
{
    public static readonly ListingFormerSymbols None = new([]);

    private readonly Dictionary<string, (Guid ListingId, DateOnly From, DateOnly Through)[]> _spans;

    public ListingFormerSymbols(IEnumerable<EquityListingFormerSymbol> spans)
    {
        _spans = spans
            .Where(span => !string.IsNullOrEmpty(span.Ticker) && span.HeldFrom <= span.HeldThrough)
            .GroupBy(span => span.Ticker, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .Select(span => (span.EquityListingId, span.HeldFrom, span.HeldThrough))
                        .ToArray(),
                StringComparer.Ordinal
            );
    }

    public bool IsEmpty => _spans.Count == 0;

    /// <summary>The listings a map names, by id: the universe a former symbol may name.</summary>
    public static Dictionary<Guid, EquityListingReference> Universe(
        IReadOnlyDictionary<string, EquityListingReference> map
    ) =>
        map
            .Values.DistinctBy(listing => listing.EquityListingId)
            .ToDictionary(listing => listing.EquityListingId);

    /// <summary>
    /// Active <c>(EquityListingId, Ticker)</c> former-symbol claims whose listing is present in
    /// <paramref name="universe"/>.
    /// </summary>
    public HashSet<(Guid EquityListingId, string SourceTicker)> ActiveClaims(
        IReadOnlyDictionary<Guid, EquityListingReference> universe
    )
    {
        var claims = new HashSet<(Guid, string)>();
        foreach (var (ticker, spans) in _spans)
        {
            foreach (var span in spans)
            {
                if (universe.ContainsKey(span.ListingId))
                    claims.Add((span.ListingId, ticker));
            }
        }
        return claims;
    }

    /// <summary>
    /// The map plus each former symbol that named a listing of <paramref name="universe"/> on
    /// <paramref name="date"/>; the same instance when none did (see the range overload).
    /// </summary>
    public Dictionary<string, EquityListingReference> Overlay(
        Dictionary<string, EquityListingReference> admitted,
        IReadOnlyDictionary<Guid, EquityListingReference> universe,
        IReadOnlyDictionary<string, EquityListingReference> held,
        DateOnly date
    ) => Overlay(admitted, universe, held, date, date);

    /// <summary>
    /// The map plus each former symbol that named a listing of <paramref name="universe"/> on every
    /// day from <paramref name="from"/> through <paramref name="through"/>, keyed by the symbol
    /// exactly as recorded and carrying it as the listed ticker; the same instance when none did.
    /// A symbol the map or <paramref name="held"/> holds keeps its holder, and one that two
    /// listings' spans reach within the range names neither.
    /// </summary>
    /// <param name="held">
    /// The symbols every current listing holds, those a map filtered to a subset leaves out too.
    /// </param>
    public Dictionary<string, EquityListingReference> Overlay(
        Dictionary<string, EquityListingReference> admitted,
        IReadOnlyDictionary<Guid, EquityListingReference> universe,
        IReadOnlyDictionary<string, EquityListingReference> held,
        DateOnly from,
        DateOnly through
    )
    {
        if (IsEmpty)
            return admitted;

        var recovered = _spans
            .Where(entry => !admitted.ContainsKey(entry.Key) && !held.ContainsKey(entry.Key))
            .Select(entry =>
                (
                    Ticker: entry.Key,
                    Reaching: entry
                        .Value.Where(span => span.From <= through && span.Through >= from)
                        .ToArray()
                )
            )
            .Where(entry =>
                entry.Reaching.Length == 1
                && entry.Reaching[0].From <= from
                && through <= entry.Reaching[0].Through
                && universe.ContainsKey(entry.Reaching[0].ListingId)
            )
            .Select(entry =>
                (
                    entry.Ticker,
                    Listing: universe[entry.Reaching[0].ListingId] with
                    {
                        ListedTicker = entry.Ticker,
                    }
                )
            )
            .ToList();
        if (recovered.Count == 0)
            return admitted;

        var overlaid = new Dictionary<string, EquityListingReference>(admitted, admitted.Comparer);
        foreach (var (ticker, listing) in recovered)
            overlaid.TryAdd(ticker, listing);
        return overlaid;
    }

    /// <summary>The former symbols <c>Overlay</c> added to <paramref name="admitted"/>.</summary>
    public static Dictionary<string, EquityListingReference> Recovered(
        Dictionary<string, EquityListingReference> overlaid,
        Dictionary<string, EquityListingReference> admitted
    ) =>
        ReferenceEquals(overlaid, admitted)
            ? new Dictionary<string, EquityListingReference>(admitted.Comparer)
            : overlaid
                .Where(entry => !admitted.ContainsKey(entry.Key))
                .ToDictionary(entry => entry.Key, entry => entry.Value, admitted.Comparer);
}
