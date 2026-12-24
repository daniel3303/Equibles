using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.CorporateActions.Data;

/// <summary>
/// A captured split normally ends a raw-price window: stored bars carry no row-level basis
/// metadata, so bars on opposite sides of one may sit on different provider bases. The single
/// exception is a split whose price reconciliation is stamped applied for this exact listed
/// series: that stamp is written only after the full-history replacement rebased the whole
/// series in one transaction and re-checked every effective split, and the worker keeps
/// re-auditing a material marker against the stored closes at the boundary. Only the consumers
/// that opt in cross such a split: charts (<see cref="ChartWindow"/>) and backtests on
/// <see cref="RemainingBoundaries"/>, the 52-week ranges (<see cref="RangeWindow"/>) on the stricter
/// <see cref="RemainingRangeBoundaries"/>. Day changes still clip.
/// The stamp says a rewrite ran, not what the closes look like now; <see cref="WindowOnEvidence"/> reads
/// that, for a listing of any country and a ratio of any size, and may carry a window over a split the
/// stamp cannot. Outside the United States no stamp is trusted: <see cref="VenueWindow"/> reads the
/// evidence alone.
/// </summary>
public static class CertifiedSplitBasis
{
    /// <summary>
    /// A split whose ratio sits strictly between these is stamped applied without the boundary
    /// check against the stored closes, so its stamp alone confirms nothing.
    /// </summary>
    public const decimal MaterialRatioFloor = 0.5m;
    public const decimal MaterialRatioCeiling = 2m;

    // The judge's rule is the same everywhere; how often it is right was measured market by market, against a price
    // of the same company from another source. Add a market only with that count.
    private static readonly HashSet<string> CheckedVenueMarkets = ["CA", "JP"];

    /// <summary>
    /// The splits that still bound a 52-week range: <see cref="RemainingBoundaries"/>, plus every
    /// certified split whose ratio is not material. A published high or low is one figure a
    /// reader cannot check against a chart, so it crosses only a split the split history itself
    /// reports as confirmed restated.
    /// </summary>
    public static List<StockSplit> RemainingRangeBoundaries(
        IReadOnlyList<StockSplit> applicableSplits,
        string listedTicker
    )
    {
        var remaining = RemainingBoundaries(applicableSplits, listedTicker);
        return (applicableSplits ?? [])
            .Where(split => remaining.Contains(split) || !HasMaterialRatio(split))
            .ToList();
    }

    public static bool HasMaterialRatio(StockSplit split) =>
        HasMaterialRatio(split.Numerator, split.Denominator);

    public static bool HasMaterialRatio(decimal numerator, decimal denominator)
    {
        if (numerator <= 0m || denominator <= 0m)
            return false;
        var ratio = numerator / denominator;
        return ratio <= MaterialRatioFloor || ratio >= MaterialRatioCeiling;
    }

    /// <summary>
    /// The splits that still bound a raw-price window for <paramref name="listedTicker"/>:
    /// everything the caller scoped in, minus this series' own certified splits. A series whose
    /// own split history is ambiguous keeps every boundary it had.
    /// </summary>
    public static List<StockSplit> RemainingBoundaries(
        IReadOnlyList<StockSplit> applicableSplits,
        string listedTicker
    )
    {
        if (applicableSplits == null || applicableSplits.Count == 0)
            return [];
        if (string.IsNullOrWhiteSpace(listedTicker))
            return [.. applicableSplits];

        var ownSeries = applicableSplits
            .Where(split => BelongsToSeries(split, listedTicker))
            .ToList();
        // Two rows on one effective date leave the series' ratio ambiguous, and two listing IDs
        // leave the attribution itself unsettled. Neither can be certified from stored data.
        var duplicateDate = ownSeries
            .GroupBy(split => split.EffectiveDate)
            .Any(group => group.Count() > 1);
        var multipleListings =
            ownSeries.Select(split => split.EquityListingId).Distinct().Count() > 1;
        if (duplicateDate || multipleListings)
            return [.. applicableSplits];

        return applicableSplits.Where(split => !IsCertified(split, listedTicker)).ToList();
    }

    /// <summary>The window a chart draws for the US series <paramref name="listedTicker"/>.</summary>
    public static ComparablePriceWindow ChartWindow(
        DateOnly requestedStart,
        DateOnly end,
        IReadOnlyList<StockSplit> applicableSplits,
        string listedTicker
    ) =>
        WholeWindow(
            requestedStart,
            end,
            applicableSplits,
            RemainingBoundaries(applicableSplits, listedTicker),
            listedTicker
        );

    /// <summary>The window a 52-week range reads for the US series <paramref name="listedTicker"/>.</summary>
    public static ComparablePriceWindow RangeWindow(
        DateOnly requestedStart,
        DateOnly end,
        IReadOnlyList<StockSplit> applicableSplits,
        string listedTicker
    ) =>
        WholeWindow(
            requestedStart,
            end,
            applicableSplits,
            RemainingRangeBoundaries(applicableSplits, listedTicker),
            listedTicker
        );

    /// <summary>
    /// <see cref="WindowOnEvidence"/> for a US series whose reader says that a cut window starts at the split:
    /// evidence that covers only part of the days before a split does not carry the window over it.
    /// </summary>
    public static ComparablePriceWindow WholeWindow(
        DateOnly requestedStart,
        DateOnly end,
        IReadOnlyList<StockSplit> applicableSplits,
        IReadOnlyCollection<StockSplit> boundaries,
        string listedTicker
    ) =>
        WindowOnEvidence(
                requestedStart,
                end,
                applicableSplits,
                boundaries,
                SeriesListing(applicableSplits, listedTicker)
            )
            .FromSplit();

    /// <summary>
    /// The window a price history reads for one listing outside the United States. Every split the caller scoped
    /// in ends it, except one the listing's stored closes were judged to run through, and that only in a market
    /// whose judgments were checked. A cut window may start before its split
    /// (<see cref="ComparablePriceWindow.FromSplit"/> takes those days off).
    /// </summary>
    public static ComparablePriceWindow VenueWindow(
        DateOnly requestedStart,
        DateOnly end,
        IReadOnlyCollection<StockSplit> applicableSplits,
        EquityListing listing
    ) =>
        WindowOnEvidence(
            requestedStart,
            end,
            applicableSplits,
            applicableSplits,
            CheckedVenueMarkets.Contains(listing.MarketCountryCode) ? listing.Id : Guid.Empty
        );

    /// <summary>
    /// The splits of a listing's whole <paramref name="history"/> that its stored closes are not confirmed
    /// restated across: those at which a 52-week range ending on the day of the split would still be cut.
    /// </summary>
    public static List<StockSplit> UnconfirmedRestatements(
        IReadOnlyList<StockSplit> history,
        string listedTicker
    )
    {
        var venue = history
            .Select(split => split.Listing)
            .FirstOrDefault(listing => listing is { MarketCountryCode: not "US" });
        return RemainingRangeBoundaries(history, listedTicker)
            .Where(split =>
            {
                var yearBefore = split.EffectiveDate.AddDays(-365);
                var range =
                    venue == null
                        ? RangeWindow(yearBefore, split.EffectiveDate, history, listedTicker)
                        : VenueWindow(yearBefore, split.EffectiveDate, history, venue);
                return range.SplitBoundaryDate == split.EffectiveDate;
            })
            .ToList();
    }

    /// <summary>
    /// The window a figure reads from the stored closes of <paramref name="equityListingId"/> when evidence
    /// about those closes may carry it over a split. <paramref name="boundaries"/> are the splits out of
    /// <paramref name="applicableSplits"/> that end the window under the reader's own rule; one of them is
    /// crossed only when its closes were judged continuous, and no further back than that judgment reaches,
    /// so the window can start before the split that ends it. An unjudged listing keeps the reader's rule.
    /// </summary>
    public static ComparablePriceWindow WindowOnEvidence(
        DateOnly requestedStart,
        DateOnly end,
        IReadOnlyCollection<StockSplit> applicableSplits,
        IReadOnlyCollection<StockSplit> boundaries,
        Guid equityListingId
    )
    {
        var window = ComparablePriceWindow.Resolve(requestedStart, end, boundaries);
        if (!window.IsSplitLimited)
            return window;

        var newestFirst = boundaries
            .Union(applicableSplits ?? [])
            .Where(split => split.EffectiveDate > requestedStart && split.EffectiveDate <= end)
            .OrderByDescending(split => split.EffectiveDate)
            .ToList();
        for (var index = 0; index < newestFirst.Count; index++)
        {
            var split = newestFirst[index];
            if (!boundaries.Contains(split))
                continue;
            if (!split.HasContinuousPriceHistory(equityListingId))
                return window with
                {
                    Start = split.EffectiveDate,
                    SplitBoundaryDate = split.EffectiveDate,
                };

            // The evidence has to reach the split before this one, whose own evidence speaks for the days before it.
            var reach =
                index + 1 < newestFirst.Count
                    ? newestFirst[index + 1].EffectiveDate
                    : requestedStart;
            if (split.PriceHistoryEvidenceFrom > reach)
                return window with
                {
                    Start = split.PriceHistoryEvidenceFrom.Value,
                    SplitBoundaryDate = split.EffectiveDate,
                };
        }

        return window with
        {
            Start = requestedStart,
            SplitBoundaryDate = null,
        };
    }

    /// <summary>
    /// True when this split's own series was demonstrably rebased: it is bound to an exact US
    /// listing whose current symbol is <paramref name="listedTicker"/>, its ratio is usable, and
    /// its price reconciliation is stamped applied after the effective date.
    /// </summary>
    public static bool IsCertified(StockSplit split, string listedTicker) =>
        BelongsToSeries(split, listedTicker)
        && split.Numerator > 0m
        && split.Denominator > 0m
        && split.IsPriceAdjustmentApplied();

    /// <summary>The one US listing these splits belong to; empty, which no evidence names, when they name none or several.</summary>
    public static Guid SeriesListing(IReadOnlyCollection<StockSplit> splits, string listedTicker)
    {
        var listings = (splits ?? [])
            .Where(split => BelongsToSeries(split, listedTicker))
            .Select(split => split.EquityListingId.Value)
            .Distinct()
            .ToList();
        return listings.Count == 1 ? listings[0] : Guid.Empty;
    }

    // Legacy rows carry no listing, so their series can never be proved from stored data and they
    // stay boundaries, unlike ForPriceComparison, which may match them on PriceSeriesTicker.
    private static bool BelongsToSeries(StockSplit split, string listedTicker) =>
        split is { EquityListingId: not null, Listing.MarketCountryCode: "US" }
        && string.Equals(split.Listing.Ticker, listedTicker, StringComparison.OrdinalIgnoreCase);
}
