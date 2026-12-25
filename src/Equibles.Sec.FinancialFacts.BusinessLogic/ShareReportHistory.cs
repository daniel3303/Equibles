namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The report whose cover page states a count, and the company's earlier 10-Qs and 10-Ks by the day of their
/// balance sheets, newest first.
/// </summary>
internal sealed class ShareReportHistory
{
    // A quarter, and the days by which a late or changed fiscal period can stretch it.
    private const int MaximumDaysBetweenReports = 200;

    // A year of quarterly reports, and the days by which it can stretch.
    private const int ReportsInAYear = 4;
    private const int MaximumDaysInAYear = 380;

    private readonly IReadOnlySet<string> _notCommon;

    private ShareReportHistory(
        IReadOnlyList<ReportShareFigures> reports,
        IReadOnlySet<string> notCommon
    )
    {
        Reports = reports;
        _notCommon = notCommon;
    }

    /// <summary>The report of the cover page, then the earlier ones.</summary>
    public IReadOnlyList<ReportShareFigures> Reports { get; }

    public ReportShareFigures Current => Reports[0];

    /// <summary>The report before, when it is about a quarter older.</summary>
    public ReportShareFigures Previous =>
        Reports.Count > 1 && DaysSince(Reports[1]) <= MaximumDaysBetweenReports ? Reports[1] : null;

    /// <param name="report">The report whose cover page states the count.</param>
    /// <param name="filed">Every 10-Q and 10-K of the company that may bear on it.</param>
    /// <param name="notCommon">The classes of that cover page its report proves not to be common stock.</param>
    /// <returns>Null when the report has no balance sheet of its own, or an earlier report has a newer one.</returns>
    public static ShareReportHistory Of(
        ShareReport report,
        IEnumerable<ReportShareFigures> filed,
        IReadOnlySet<string> notCommon
    )
    {
        var sheets = filed
            .Where(other => other.HasSheet && other.Report.FiledDate <= report.FiledDate)
            // An amended report takes the place of the one it amends.
            .GroupBy(other => other.SheetDate)
            .Select(day =>
                day.OrderByDescending(other => other.Report == report)
                    .ThenByDescending(other => other.Report.FiledDate)
                    .First()
            )
            .OrderByDescending(other => other.SheetDate)
            .ToList();
        return sheets.Count > 0 && sheets[0].Report == report
            ? new ShareReportHistory(sheets, notCommon)
            : null;
    }

    /// <summary>
    /// The newest report that states a figure many companies give only once a year: this one, or else the last annual
    /// report. An annual report without the figure ends the search, so an older statement never outlives it.
    /// </summary>
    public ReportShareFigures NewestStating(Func<ReportShareFigures, bool> states)
    {
        foreach (var report in Reports.Take(1 + ReportsInAYear))
        {
            if (DaysSince(report) > MaximumDaysInAYear)
                return null;
            if (states(report))
                return report == Current || report.IsAnnual ? report : null;
            if (report.IsAnnual)
                return null;
        }
        return null;
    }

    /// <summary>The reports after <paramref name="source"/> and that one itself.</summary>
    public IEnumerable<ReportShareFigures> Since(ReportShareFigures source) =>
        Reports.TakeWhile(report => report.SheetDate >= source.SheetDate);

    public IReadOnlyDictionary<string, decimal> CoverOf(ReportShareFigures report) =>
        report.Cover(_notCommon);

    public int DaysSince(ReportShareFigures earlier) =>
        Current.SheetDate.DayNumber - earlier.SheetDate.DayNumber;
}
