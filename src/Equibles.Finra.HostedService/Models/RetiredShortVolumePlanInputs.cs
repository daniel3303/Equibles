using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Finra.HostedService.Services;

namespace Equibles.Finra.HostedService.Models;

/// <summary>Everything <see cref="RetiredShortVolumePlanner"/> decides from.</summary>
public sealed record RetiredShortVolumePlanInputs
{
    /// <summary>
    /// Every US listing, active and retired, whatever the import syncs: a sibling outside the filter
    /// still collides.
    /// </summary>
    public required IReadOnlyCollection<RetiredShortVolumeListing> Listings { get; init; }

    /// <summary>The unfiltered map of current symbols, keyed by the exact symbol.</summary>
    public IReadOnlyDictionary<string, EquityListingReference> ActiveHolders { get; init; } =
        new Dictionary<string, EquityListingReference>(StringComparer.Ordinal);

    public ListingSymbolStarts SymbolStarts { get; init; } = ListingSymbolStarts.None;

    public ListingFormerSymbols FormerSymbols { get; init; } = ListingFormerSymbols.None;

    /// <summary>
    /// Every issuer's first and last cover-page statement of each symbol, keyed by the separator-free
    /// symbol.
    /// </summary>
    public ILookup<string, ListingSymbolStartRule.SymbolClaim> Claims { get; init; } =
        Array.Empty<ListingSymbolStartRule.SymbolClaim>().ToLookup(_ => string.Empty);

    /// <summary>
    /// The dates of the daily short-volume rows already stored under each listing's own symbol, for the
    /// listings whose symbol another issuer stated too. A listing that was active before keeps the rows
    /// an earlier holder's symbol filed under it, and the break between the two shows where it began.
    /// </summary>
    public ILookup<Guid, DateOnly> StoredDates { get; init; } =
        Array.Empty<DateOnly>().ToLookup(_ => Guid.Empty);

    /// <summary>The exact symbols to import, or empty for all.</summary>
    public IReadOnlyCollection<string> TickersToSync { get; init; } = [];

    /// <summary>The first date the backfill reads.</summary>
    public required DateOnly Floor { get; init; }

    /// <summary>Listings delisted on this date or later are left out.</summary>
    public required DateOnly DelistedBefore { get; init; }
}
