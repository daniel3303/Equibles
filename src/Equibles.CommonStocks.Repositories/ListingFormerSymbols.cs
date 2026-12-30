using Equibles.CommonStocks.Data.Helpers;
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
    private readonly ILookup<Guid, (string Ticker, DateOnly Through)> _heldBy;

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
        _heldBy = _spans
            .SelectMany(entry =>
                entry.Value.Select(span => (span.ListingId, Ticker: entry.Key, span.Through))
            )
            .ToLookup(span => span.ListingId, span => (span.Ticker, span.Through));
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
            foreach (var span in spans.Where(span => universe.ContainsKey(span.ListingId)))
                claims.Add((span.ListingId, ticker));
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

    /// <summary>
    /// Whether a span recorded for another listing covers every day from <paramref name="from"/>
    /// through <paramref name="through"/> under exactly this symbol. It asks for no map, so a symbol
    /// <c>Overlay</c> leaves out because two listings claim it still counts as claimed here.
    /// </summary>
    public bool NamesAnother(string ticker, Guid listingId, DateOnly from, DateOnly through) =>
        _spans.TryGetValue(ticker, out var spans)
        && spans.Any(span =>
            span.ListingId != listingId && span.From <= from && through <= span.Through
        );

    /// <summary>
    /// The last date the listing is recorded under a symbol other than <paramref name="currentTicker"/>,
    /// or null when it never was. Former symbols come before the current one, so the current symbol
    /// did not name the listing on that date or any earlier one. Spans keep the separator-free symbol,
    /// so one that only spells the current ticker without its separator is not another symbol.
    /// </summary>
    public DateOnly? LastUnderAnotherSymbol(Guid listingId, string currentTicker)
    {
        if (!_heldBy.Contains(listingId))
            return null;
        var current = TickerNormalizer.NormalizeIdentity(currentTicker);
        return _heldBy[listingId]
            .Where(span => TickerNormalizer.NormalizeIdentity(span.Ticker) != current)
            .Max(span => (DateOnly?)span.Through);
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
