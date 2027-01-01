using Equibles.CommonStocks.Data.Helpers;
using Equibles.Holdings.Data.Extensions;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories.Extensions;

public static class IssuerChurnQueries
{
    /// <summary>
    /// Each issuer's filers that entered and left between two 13F quarters: the numbers
    /// GetQuarterlyNewSoldOutPositions defines, computed as two grouped passes instead of its
    /// correlated NOT-EXISTS probes. A missing position proves an entry or exit only when its filer
    /// reported a 13F for the other quarter, so only filers of both quarters count: a first-time
    /// filer's book is no buy and a confidential quarter is no sale.
    /// </summary>
    /// <remarks>
    /// The inner grouping collapses the two-quarter slice to one row per issuer and filer with
    /// presence flags, and the outer one counts them. The probes re-seeked the index once per
    /// scanned row, millions of lookups at production scale, where this is one index-only scan plus
    /// two hash aggregates.
    /// </remarks>
    public static IQueryable<MarketWideStockChurn> IssuerChurn(
        this DbContext dbContext,
        DateOnly reportDate,
        DateOnly previousReportDate
    )
    {
        var filedCurrent = dbContext.Filed13FHolderIds(reportDate);
        var filedPrevious = dbContext.Filed13FHolderIds(previousReportDate);
        return dbContext
            .Set<InstitutionalHolding>()
            .TagWithCallSite()
            // Each row needs its filer in the other quarter's set. Written as one OR per side so
            // Postgres keeps the ReportDate index scan and probes each set as a hashed subplan;
            // a bare IN is pulled up into a join whose estimates explode.
            .Where(h =>
                (h.ReportDate == reportDate || h.ReportDate == previousReportDate)
                && h.FilingType == FilingType.Form13F
                && UsEquityDirectory.MainLine(h.Issuer).Active
                && (h.ReportDate == reportDate || filedCurrent.Contains(h.InstitutionalHolderId))
                && (
                    h.ReportDate == previousReportDate
                    || filedPrevious.Contains(h.InstitutionalHolderId)
                )
            )
            .GroupBy(h => new { h.EquityIssuerId, h.InstitutionalHolderId })
            .Select(g => new
            {
                g.Key.EquityIssuerId,
                HasCurrent = g.Max(h => h.ReportDate == reportDate ? 1 : 0),
                HasPrevious = g.Max(h => h.ReportDate == previousReportDate ? 1 : 0),
            })
            .GroupBy(p => p.EquityIssuerId)
            .Select(g => new MarketWideStockChurn
            {
                CommonStockId = g.Key,
                NewFilerCount = g.Count(p => p.HasCurrent == 1 && p.HasPrevious == 0),
                SoldOutFilerCount = g.Count(p => p.HasPrevious == 1 && p.HasCurrent == 0),
            });
    }
}
