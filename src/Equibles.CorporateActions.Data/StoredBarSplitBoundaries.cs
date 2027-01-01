using Equibles.CorporateActions.Data.Models;

namespace Equibles.CorporateActions.Data;

/// <summary>
/// The split days no single bar may combine stored sessions across, open to volume alike. Only an applied
/// price reconciliation counts, since it replaced the whole stored history at once. A verdict that the closes run
/// through a split proves nothing about volume, so such a split stays a boundary here even where
/// <see cref="CertifiedSplitBasis.ChartWindow"/> crosses it.
/// </summary>
/// <remarks>
/// Pass every effective split of the issuer with its listing loaded, never a window of them: whether a series' own
/// history is ambiguous depends on all of it, and one month must not change with the range asked for.
/// </remarks>
public static class StoredBarSplitBoundaries
{
    /// <summary>
    /// The boundaries of the US listing whose bars are read. An applied split with a ratio that is not material
    /// stays one, because it was stamped without a check against the stored closes.
    /// </summary>
    /// <remarks>
    /// An attributed split belongs to its listing, never to a ticker: a listing can be renamed, and its old ticker
    /// reused, between resolving a ticker and reading the bars. <paramref name="listingTickers"/> only places splits
    /// recorded without a listing. Pass the ticker the read resolved and the one stored beside the splits; such a
    /// split under any other ticker names another series, and one under no ticker bounds every series.
    /// </remarks>
    public static List<DateOnly> ForUsSeries(
        IEnumerable<StockSplit> issuerSplits,
        Guid listingId,
        IReadOnlyCollection<string> listingTickers
    )
    {
        var applicable = PriceSeriesSplitScope
            .ForPriceComparison(issuerSplits, listingId)
            .Where(split =>
                split.EquityListingId != null
                || split.PriceSeriesTicker == null
                || listingTickers.Contains(
                    split.PriceSeriesTicker,
                    StringComparer.OrdinalIgnoreCase
                )
            )
            .ToList();
        // The certificate compares tickers too, so it takes the one loaded with this listing's own splits.
        var storedTicker = applicable
            .FirstOrDefault(split => split.EquityListingId == listingId)
            ?.Listing?.Ticker;
        return Days(CertifiedSplitBasis.RemainingRangeBoundaries(applicable, storedTicker));
    }

    /// <summary>
    /// The boundaries of one listing outside the United States, where no applied stamp is trusted: each of its
    /// splits, and each whose listing is unknown.
    /// </summary>
    public static List<DateOnly> ForVenue(IEnumerable<StockSplit> issuerSplits, Guid listingId) =>
        Days(PriceSeriesSplitScope.ForPriceComparison(issuerSplits, listingId));

    private static List<DateOnly> Days(IEnumerable<StockSplit> splits) =>
        splits.Select(split => split.EffectiveDate).Distinct().Order().ToList();
}
