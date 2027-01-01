using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.CorporateActions.Data;

/// <summary>
/// Selects captured splits that belong to one exact listed price series.
/// </summary>
public static class PriceSeriesSplitScope
{
    /// <summary>
    /// An unqualified source symbol refers to a U.S. listing; unknown attribution is never primary evidence.
    /// </summary>
    public static List<StockSplit> ForListing(
        IEnumerable<StockSplit> splits,
        string primaryTicker,
        string listedTicker
    )
    {
        if (splits == null || string.IsNullOrWhiteSpace(listedTicker))
            return [];

        var matching = splits
            .Where(split =>
                split.PriceSeriesTicker != null
                && (split.EquityListingId == null || split.Listing?.MarketCountryCode == "US")
                && string.Equals(
                    split.EquityListingId == null ? split.PriceSeriesTicker : split.Listing.Ticker,
                    listedTicker,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .ToList();
        return
            matching
                .Where(split => split.EquityListingId != null)
                .Select(split => split.EquityListingId)
                .Distinct()
                .Take(2)
                .Count() > 1
            ? []
            : matching
                .GroupBy(split => split.EffectiveDate)
                .Where(group => group.Count() == 1)
                .Select(group => group.Single())
                .ToList();
    }

    /// <summary>
    /// The splits that can concern one exact US line, for the ticker-keyed reads of this class. A split of the company's
    /// other listing under the same ticker never restates this line's rows. One that names only the ticker counts when
    /// the line alone held it that day; on a day another listing could have held it too, it stays without its ticker, as
    /// one of unknown attribution, which supplies no ratio and leaves the basis unresolved.
    /// </summary>
    public static List<StockSplit> OfLine(
        IEnumerable<StockSplit> splits,
        EquityListing line,
        UsListingDays days
    ) =>
        splits
            ?.Where(split => !IsAnotherLines(split, line, days))
            .Select(split =>
                NamesOnlyTheTicker(split, line) && !days.HoldsAlone(split.EffectiveDate)
                    ? Unattributed(split)
                    : split
            )
            .ToList()
        ?? [];

    private static bool IsAnotherLines(StockSplit split, EquityListing line, UsListingDays days) =>
        NamesOnlyTheTicker(split, line)
            ? !days.Holds(split.EffectiveDate)
            : split.EquityListingId != null
                && split.EquityListingId != line.Id
                && split.Listing is { MarketCountryCode: "US" } other
                && SameTicker(other.Ticker, line.Ticker);

    private static bool NamesOnlyTheTicker(StockSplit split, EquityListing line) =>
        split.EquityListingId == null && SameTicker(split.PriceSeriesTicker, line.Ticker);

    private static StockSplit Unattributed(StockSplit split) =>
        new()
        {
            Id = split.Id,
            EquityIssuerId = split.EquityIssuerId,
            EffectiveDate = split.EffectiveDate,
            Numerator = split.Numerator,
            Denominator = split.Denominator,
            Source = split.Source,
        };

    private static bool SameTicker(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    public static List<StockSplit> ForListing(IEnumerable<StockSplit> splits, Guid listingId) =>
        splits?.Where(split => split.EquityListingId == listingId).ToList() ?? [];

    /// <summary>
    /// Dates one listing's raw series cannot safely cross: its own splits plus every split whose
    /// listing is unknown, which never supply a restatement ratio.
    /// </summary>
    public static List<StockSplit> ForPriceComparison(
        IEnumerable<StockSplit> splits,
        Guid listingId
    ) =>
        splits
            ?.Where(split =>
                split.EquityListingId == null
                || split.EquityListingId == listingId
                || split.Listing == null
            )
            .ToList()
        ?? [];

    public static bool HasUnresolvedBasis(
        IEnumerable<StockSplit> splits,
        Guid listingId,
        DateOnly asOf
    )
    {
        var after = splits?.Where(split => split.EffectiveDate > asOf).ToList() ?? [];
        if (after.Any(split => split.EquityListingId == null))
            return true;
        var matching = ForListing(after, listingId);
        return matching.Any(split => split.Numerator <= 0 || split.Denominator <= 0)
            || matching.GroupBy(split => split.EffectiveDate).Any(group => group.Count() > 1);
    }

    public static bool HasUnresolvedBasis(
        IEnumerable<StockSplit> splits,
        string listedTicker,
        DateOnly asOf
    )
    {
        var all = splits?.ToList() ?? [];
        var after = all.Where(split => split.EffectiveDate > asOf).ToList();
        if (
            after.Any(split =>
                split.PriceSeriesTicker == null
                || split.EquityListingId != null && split.Listing == null
            )
        )
            return true;
        var matching = ForPriceComparison(after, listedTicker);
        return matching.Any(split => split.Numerator <= 0 || split.Denominator <= 0)
            || matching.GroupBy(split => split.EffectiveDate).Any(group => group.Count() > 1)
            || matching.Count > 0
                && ForPriceComparison(all, listedTicker)
                    .Where(split => split.EquityListingId != null)
                    .Select(split => split.EquityListingId)
                    .Distinct()
                    .Skip(1)
                    .Any();
    }

    /// <summary>
    /// Dates that raw prices cannot safely cross. Unknown attribution remains an exclusion
    /// boundary for every issuer listing; these rows must never supply a restatement ratio.
    /// </summary>
    public static List<StockSplit> ForPriceComparison(
        IEnumerable<StockSplit> splits,
        string listedTicker
    ) =>
        splits
            ?.Where(split =>
                split.PriceSeriesTicker == null
                || split.EquityListingId != null && split.Listing == null
                || (split.EquityListingId == null || split.Listing.MarketCountryCode == "US")
                    && string.Equals(
                        split.EquityListingId == null
                            ? split.PriceSeriesTicker
                            : split.Listing.Ticker,
                        listedTicker,
                        StringComparison.OrdinalIgnoreCase
                    )
            )
            .ToList()
        ?? [];
}
