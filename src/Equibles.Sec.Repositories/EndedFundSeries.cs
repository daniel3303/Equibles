using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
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
/// reported the series' own fiscal year again, a period in the same month a year or more after the
/// series' newest annual report, and the series has filed no portfolio report for a date after
/// that period. Only that month's report was due to name the series: the store can lack a whole
/// fiscal-year group of a registrant, and another group's report never ends a series. A series
/// whose whole group moved its fiscal year end therefore ends only by a final portfolio report. A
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
                    && later.ReportEndingPeriod.Month == last.ReportEndingPeriod.Month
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
    /// Whether a date falls more than a quarter after a series' last report. Trading or positions
    /// that late belong to whatever carries the symbol or the CUSIP now, never to the ended fund.
    /// </summary>
    public static bool IsAfterItsEnd(DateOnly date, DateOnly lastReport) =>
        date > EndOf(lastReport);

    /// <summary>
    /// The last date that still belongs to a series whose last report is <paramref name="lastReport"/>:
    /// a fund trades on, and its final positions are filed, for up to a quarter after that report.
    /// </summary>
    public static DateOnly EndOf(DateOnly lastReport) => lastReport.AddMonths(3);

    /// <summary>
    /// Every ticker the given ended series (from <see cref="Load"/>) carried: each class ticker of
    /// their fund-directory rows, and each ticker their newest annual report lists on an exchange or
    /// for a share class, with the series' last report.
    /// </summary>
    public static async Task<List<EndedSeriesTicker>> LoadTickers(
        DbContext dbContext,
        IReadOnlyDictionary<string, DateOnly> ended,
        CancellationToken cancellationToken
    )
    {
        string[] ids = [.. ended.Keys];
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
        return
        [
            .. directory
                .Concat(listed)
                .Concat(classes)
                .Select(row => new EndedSeriesTicker
                {
                    SeriesId = row.SeriesId,
                    Ticker = row.Ticker,
                    EquityIssuerId = row.EquityIssuerId,
                    RegistrantCik = row.RegistrantCik,
                    LastReport = ended[row.SeriesId],
                }),
        ];
    }

    /// <summary>
    /// Each symbol an ended series carried, with the issuer whose fund it was: the owner of its
    /// fund-directory row, or the one issuer holding the CIK that filed its annual report. A symbol
    /// a live series of that issuer still carries has no home there. The newest last report wins
    /// when several ended series of one issuer carried the symbol.
    /// </summary>
    public static async Task<List<EndedSeriesHome>> LoadHomes(
        DbContext dbContext,
        IReadOnlyDictionary<string, DateOnly> ended,
        CancellationToken cancellationToken
    )
    {
        var tickers = await LoadTickers(dbContext, ended, cancellationToken);
        var ciks = tickers
            .Where(ticker => ticker.EquityIssuerId == null)
            .Select(ticker => CikOf(ticker.RegistrantCik))
            .Where(cik => cik != null)
            .Distinct()
            .ToList();
        var issuersByCik = (
            await dbContext
                .Set<EquityIssuer>()
                .Where(issuer => issuer.Cik != null && ciks.Contains(issuer.Cik.TrimStart('0')))
                .Select(issuer => new { issuer.Id, issuer.Cik })
                .ToListAsync(cancellationToken)
        )
            .GroupBy(issuer => CikOf(issuer.Cik))
            .Where(holders => holders.Count() == 1)
            .ToDictionary(holders => holders.Key, holders => holders.Single().Id);
        var homes = tickers
            .Select(ticker =>
                (
                    Ticker: TickerNormalizer.NormalizeDashListed(ticker.Ticker),
                    IssuerId: ticker.EquityIssuerId
                        ?? (
                            issuersByCik.TryGetValue(CikOf(ticker.RegistrantCik) ?? "", out var id)
                                ? id
                                : null
                        ),
                    ticker.LastReport
                )
            )
            .Where(home => home.Ticker != null && home.IssuerId != null)
            .GroupBy(home => (home.Ticker, IssuerId: home.IssuerId.Value))
            .ToDictionary(home => home.Key, home => home.Max(row => row.LastReport));
        var homeTickers = homes.Keys.Select(home => home.Ticker).Distinct().ToList();
        string[] seriesIds = [.. ended.Keys];
        var live = (
            await dbContext
                .Set<FundSeries>()
                .Where(series =>
                    series.EquityIssuerId != null
                    && (series.SeriesId == null || !seriesIds.Contains(series.SeriesId))
                    && series.ClassTickers.Any(ticker => homeTickers.Contains(ticker))
                )
                .Select(series => new { series.EquityIssuerId, series.ClassTickers })
                .ToListAsync(cancellationToken)
        )
            .SelectMany(series =>
                series.ClassTickers.Select(ticker => (ticker, series.EquityIssuerId.Value))
            )
            .ToHashSet();
        return
        [
            .. homes
                .Where(home => !live.Contains(home.Key))
                .OrderBy(home => home.Key.Ticker, StringComparer.Ordinal)
                .ThenBy(home => home.Key.IssuerId)
                .Select(home => new EndedSeriesHome(
                    home.Key.Ticker,
                    home.Key.IssuerId,
                    home.Value
                )),
        ];
    }

    private static string CikOf(string cik) =>
        string.IsNullOrWhiteSpace(cik) ? null
        : cik.Trim().TrimStart('0') is { Length: > 0 } trimmed ? trimmed
        : null;
}
