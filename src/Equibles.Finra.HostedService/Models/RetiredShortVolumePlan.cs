using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;

namespace Equibles.Finra.HostedService.Models;

/// <summary>
/// The retired listings the short-volume backfill files history for, the ones it refuses, and the
/// listings each symbol names on a date.
/// </summary>
public sealed class RetiredShortVolumePlan
{
    private readonly ILookup<string, RetiredShortVolumeListing> _listings;
    private readonly ILookup<string, EquityListingReference> _activeHolders;
    private readonly ListingSymbolStarts _symbolStarts;
    private readonly ListingFormerSymbols _formerSymbols;

    /// <param name="listings">The US listings planned from, keyed by the exact symbol.</param>
    /// <param name="activeHolders">The active listings of each symbol, keyed by the exact symbol.</param>
    public RetiredShortVolumePlan(
        IReadOnlyList<RetiredShortVolumeAdmission> admitted,
        IReadOnlyList<RetiredShortVolumeRefusal> refused,
        ILookup<string, RetiredShortVolumeListing> listings,
        ILookup<string, EquityListingReference> activeHolders,
        ListingSymbolStarts symbolStarts,
        ListingFormerSymbols formerSymbols
    )
    {
        Admitted = admitted;
        Refused = refused;
        _listings = listings;
        _activeHolders = activeHolders;
        _symbolStarts = symbolStarts;
        _formerSymbols = formerSymbols;
    }

    public IReadOnlyList<RetiredShortVolumeAdmission> Admitted { get; }

    public IReadOnlyList<RetiredShortVolumeRefusal> Refused { get; }

    /// <summary>
    /// The retired listing each symbol names on the date. A symbol an active listing or a recorded
    /// former symbol claims that day is left out, and so is one that would name two retired listings.
    /// </summary>
    public Dictionary<string, EquityListingReference> AdmittedOn(DateOnly date) =>
        Admitted
            .Where(admission =>
                admission.From <= date
                && date <= admission.Through
                && !IsHeldByAnother(
                    admission.Listing,
                    date,
                    date,
                    _activeHolders,
                    _symbolStarts,
                    _formerSymbols
                )
            )
            .GroupBy(admission => admission.Listing.ListedTicker, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(
                group => group.Key,
                group => group.Single().Listing,
                StringComparer.Ordinal
            );

    /// <summary>
    /// The admitted listings the plan no longer holds for: the US listings of their symbol are not the
    /// ones it was built from, because one traded again, went, changed its dates or joined them.
    /// </summary>
    /// <param name="admitted">What <see cref="AdmittedOn"/> returned for a date.</param>
    /// <param name="current">Every US listing of those symbols as stored now.</param>
    public HashSet<Guid> Outdated(
        IReadOnlyDictionary<string, EquityListingReference> admitted,
        IEnumerable<RetiredShortVolumeListing> current
    )
    {
        var stored = current.ToLookup(listing => listing.Ticker, StringComparer.Ordinal);
        return admitted
            .Where(entry => !_listings[entry.Key].ToHashSet().SetEquals(stored[entry.Key]))
            .Select(entry => entry.Value.EquityListingId)
            .ToHashSet();
    }

    /// <summary>
    /// Whether one other listing holds the retired listing's symbol on every date of the range.
    /// </summary>
    internal static bool IsHeldByAnother(
        EquityListingReference retired,
        DateOnly from,
        DateOnly through,
        ILookup<string, EquityListingReference> activeHolders,
        ListingSymbolStarts symbolStarts,
        ListingFormerSymbols formerSymbols
    ) =>
        // An active listing holds its symbol from its start on, so the first date answers for all.
        activeHolders[retired.ListedTicker].Any(holder => symbolStarts.Admits(holder, from))
        || formerSymbols.NamesAnother(retired.ListedTicker, retired.EquityListingId, from, through);
}
