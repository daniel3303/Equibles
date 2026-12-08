using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

/// <summary>
/// The one definition of a fund series that has ended, shared by every lane that must stop a
/// series' last report from speaking for its symbol: that report names the symbol for ever, while
/// the listing can outlive the fund and the symbol pass to another issuer's.
/// </summary>
/// <remarks>
/// A series ended when its newest portfolio report is marked final, or when its registrant has
/// reported a period a year or more after the series' newest annual report, one the series was
/// due in, and the series has filed no portfolio report for a date after that period. The stored
/// annual reports can lack one a registrant filed, so a missing report alone ends nothing. A
/// report is superseded within its registrant only, and a series without a SEC id is never read.
/// </remarks>
public static class EndedFundSeries
{
    /// <summary>Every ended series; one can appear once per arm, each with its own last period.</summary>
    public static IQueryable<EndedSeries> Query(DbContext dbContext)
    {
        var reports = dbContext.Set<NCenFundReport>();
        var series = dbContext.Set<FundSeries>();
        var lapsed =
            from last in reports
            where
                !last.IsSuperseded
                && last.SeriesId != null
                && last.SeriesId != ""
                && last.RegistrantCik != null
                && !reports.Any(newer =>
                    newer.SeriesId == last.SeriesId
                    && !newer.IsSuperseded
                    && newer.ReportEndingPeriod > last.ReportEndingPeriod
                )
            let due = reports
                .Where(later =>
                    later.RegistrantCik == last.RegistrantCik
                    && !later.IsSuperseded
                    && later.ReportEndingPeriod >= last.ReportEndingPeriod.AddYears(1)
                )
                .Min(later => (DateOnly?)later.ReportEndingPeriod)
            where
                due != null
                && !series.Any(alive =>
                    alive.SeriesId == last.SeriesId && alive.LatestReportPeriodDate > due
                )
            select new EndedSeries
            {
                SeriesId = last.SeriesId,
                LastReportPeriod =
                    series
                        .Where(portfolio =>
                            portfolio.SeriesId == last.SeriesId
                            && portfolio.LatestReportPeriodDate > last.ReportEndingPeriod
                        )
                        .Max(portfolio => (DateOnly?)portfolio.LatestReportPeriodDate)
                    ?? last.ReportEndingPeriod,
            };
        var final =
            from portfolio in series
            join filing in dbContext.Set<NportFiling>()
                on portfolio.LatestNportFilingId equals filing.Id
            where filing.IsFinalFiling && portfolio.SeriesId != null && portfolio.SeriesId != ""
            select new EndedSeries
            {
                SeriesId = portfolio.SeriesId,
                LastReportPeriod = portfolio.LatestReportPeriodDate,
            };
        return lapsed.Union(final);
    }

    /// <summary>Every ended series id, with the later of its two last periods.</summary>
    public static async Task<Dictionary<string, DateOnly>> Load(
        DbContext dbContext,
        CancellationToken cancellationToken
    ) =>
        (await Query(dbContext).ToListAsync(cancellationToken))
            .GroupBy(ended => ended.SeriesId, StringComparer.Ordinal)
            .ToDictionary(
                ended => ended.Key,
                ended => ended.Max(row => row.LastReportPeriod),
                StringComparer.Ordinal
            );

    /// <summary>
    /// Every ticker the given series carried: each class ticker of their fund-directory rows, and
    /// each ticker their newest annual report lists on an exchange or for a share class.
    /// </summary>
    public static async Task<List<EndedSeriesTicker>> LoadTickers(
        DbContext dbContext,
        IReadOnlyCollection<string> seriesIds,
        CancellationToken cancellationToken
    )
    {
        var ids = seriesIds as string[] ?? [.. seriesIds];
        if (ids.Length == 0)
            return [];
        var reports = dbContext.Set<NCenFundReport>();
        var newest = reports.Where(report =>
            !report.IsSuperseded
            && ids.Contains(report.SeriesId)
            && !reports.Any(newer =>
                newer.SeriesId == report.SeriesId
                && !newer.IsSuperseded
                && newer.ReportEndingPeriod > report.ReportEndingPeriod
            )
        );
        // Class tickers are an array column, flattened once read.
        var directory = (
            await dbContext
                .Set<FundSeries>()
                .AsNoTracking()
                .Where(series => ids.Contains(series.SeriesId))
                .ToListAsync(cancellationToken)
        ).SelectMany(series =>
            series.ClassTickers.Select(ticker => new EndedSeriesTicker
            {
                SeriesId = series.SeriesId,
                Ticker = ticker,
                EquityIssuerId = series.EquityIssuerId,
                RegistrantCik = series.RegistrantCik,
            })
        );
        var listed = await newest
            .SelectMany(
                report => report.ExchangeListings.Where(listing => listing.Ticker != null),
                (report, listing) =>
                    new EndedSeriesTicker
                    {
                        SeriesId = report.SeriesId,
                        Ticker = listing.Ticker,
                        EquityIssuerId = null,
                        RegistrantCik = report.RegistrantCik,
                    }
            )
            .ToListAsync(cancellationToken);
        var classes = await newest
            .SelectMany(
                report => report.ShareClasses.Where(shareClass => shareClass.Ticker != null),
                (report, shareClass) =>
                    new EndedSeriesTicker
                    {
                        SeriesId = report.SeriesId,
                        Ticker = shareClass.Ticker,
                        EquityIssuerId = null,
                        RegistrantCik = report.RegistrantCik,
                    }
            )
            .ToListAsync(cancellationToken);
        return [.. directory, .. listed, .. classes];
    }
}
