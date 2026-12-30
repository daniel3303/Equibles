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
    /// The boundaries of the US series <paramref name="listedTicker"/>. An applied split with a ratio that is not
    /// material stays one, because it was stamped without a check against the stored closes.
    /// </summary>
    public static List<DateOnly> ForUsSeries(
        IEnumerable<StockSplit> issuerSplits,
        string listedTicker
    ) =>
        Days(
            CertifiedSplitBasis.RemainingRangeBoundaries(
                PriceSeriesSplitScope.ForPriceComparison(issuerSplits, listedTicker),
                listedTicker
            )
        );

    /// <summary>
    /// The boundaries of one listing outside the United States, where no applied stamp is trusted: each of its
    /// splits, and each whose listing is unknown.
    /// </summary>
    public static List<DateOnly> ForVenue(IEnumerable<StockSplit> issuerSplits, Guid listingId) =>
        Days(PriceSeriesSplitScope.ForPriceComparison(issuerSplits, listingId));

    private static List<DateOnly> Days(IEnumerable<StockSplit> splits) =>
        splits.Select(split => split.EffectiveDate).Distinct().Order().ToList();
}
