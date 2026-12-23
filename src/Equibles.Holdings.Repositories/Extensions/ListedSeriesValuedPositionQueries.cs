using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;

namespace Equibles.Holdings.Repositories.Extensions;

public static class ListedSeriesValuedPositionQueries
{
    /// <summary>
    /// The 13F common-share rows of one listed series at a quarter end that state both a share
    /// count and a filed value: the quarter's other holders a split-basis suspect is judged by.
    /// The row key is read on purpose: no index carries it, so the planner seeks the series in the
    /// listing index, where a covered read of a fund trust's unlabelled rows probes every filer of
    /// the quarter.
    /// </summary>
    public static IQueryable<ListedSeriesValuedPosition> ValuedSharePositionsOfListedSeries(
        this IQueryable<InstitutionalHolding> holdings,
        Guid issuerId,
        string listedTicker,
        DateOnly reportDate
    ) =>
        holdings
            .Where(h =>
                h.EquityIssuerId == issuerId
                && h.ReportDate == reportDate
                && h.ListedTicker == listedTicker
                && h.FilingType == FilingType.Form13F
                && h.ShareType == ShareType.Shares
                && h.OptionType == null
                && h.Shares > 0
                && h.FiledValue > 0
            )
            .Select(h => new ListedSeriesValuedPosition
            {
                HoldingId = h.Id,
                AccessionNumber = h.AccessionNumber,
                Shares = h.Shares,
                FiledValue = h.FiledValue,
            });
}
