using Equibles.CommonStocks.Repositories.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.Holdings.BusinessLogic.Models;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// Holdings rows name a company, a ticker and a day, never a listing. So a read that names a listing by its ID keeps to the
/// days that listing alone could have held the ticker, or it would answer with a sibling's holders.
/// </summary>
public static class HoldingsLineScope
{
    /// <summary>
    /// <paramref name="line"/> when it bounds a read of <paramref name="listedTicker"/>: the read is of that one listing, or
    /// another listing of the company had the same ticker. Null when the read is the company's, as it stays beside a listing
    /// no date places, which leaves no quarter to tell the two apart by.
    /// </summary>
    public static NamedUsLine Bounding(NamedUsLine line, string listedTicker, bool exactListing) =>
        line != null
        && (
            exactListing
            || line.Days.Siblings is { Count: > 0 } siblings
                && siblings.All(sibling => sibling.Bounded)
        )
        && string.Equals(line.Listing.Ticker, listedTicker, StringComparison.OrdinalIgnoreCase)
            ? line
            : null;

    /// <summary>The report dates that are the line's; every one without a line.</summary>
    public static List<DateOnly> Dates(NamedUsLine line, List<DateOnly> reportDates) =>
        line == null ? reportDates : reportDates.Where(line.Days.HoldsAlone).ToList();

    /// <summary>The splits that can concern the line; every one without a line.</summary>
    public static List<StockSplit> Splits(NamedUsLine line, List<StockSplit> splits) =>
        line == null ? splits : PriceSeriesSplitScope.OfLine(splits, line.Listing, line.Days);

    /// <summary>The withheld filers whose last disclosed position was in the line; every one without a line.</summary>
    public static IReadOnlyList<HoldingsExcludedFiler> Withheld(
        NamedUsLine line,
        DateOnly reportDate,
        IReadOnlyList<HoldingsExcludedFiler> filers
    ) =>
        line == null
            ? filers
            : filers
                .Where(filer =>
                    line.Days.HoldsAlone(
                        filer.DisclosedFor ?? HoldingsCorpusCoverage.PreviousQuarterEnd(reportDate)
                    )
                )
                .ToList();
}
