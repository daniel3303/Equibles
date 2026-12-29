namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// One annual report as SEC Company Facts states it: the fiscal year SEC records for the filing
/// (the filer's own document fiscal year, shared by every value in that filing, comparatives
/// included) beside the fiscal year this importer stamps on the report's own full-year period.
/// </summary>
public readonly record struct AnnualReportFiscalYear(
    string Accession,
    DateOnly Filed,
    DateOnly PeriodEnd,
    int SecFiscalYear,
    int StoredFiscalYear
);

/// <summary>
/// Reads how a company names its fiscal year from its newest annual reports: the difference
/// between the year the filer wrote on the report and the year the report's period is stored
/// under (the calendar year it ends in).
/// </summary>
public static class FiscalYearNaming
{
    // Filers mistype the document fiscal year often enough that one report settles nothing
    // against another: of 132 January and February year-end companies read on 2026-11-15, the
    // newest three reports disagreed for 14. Every report read must give the same answer.
    internal const int ReportsRead = 3;

    // The majority reading takes seven fiscal years in a row and lets two of them be mistyped.
    private const int MajorityReportsRead = 7;
    private const int MajorityReportsAgreeing = 5;

    // A year named for the calendar year it starts in ends early in the next one. Later year
    // ends are never named that way, so a lower year there is a typing error, not a naming.
    private const int LastEarlyYearEndMonth = 3;

    private const int FirstWeekDays = 7;

    /// <summary>
    /// 0 when the company names its fiscal year for the calendar year it ends in, -1 when it
    /// names it for the year it starts in, null when its newest reports do not settle it.
    /// </summary>
    public static int? Read(IEnumerable<AnnualReportFiscalYear> reports)
    {
        var newest = NewestByFiscalYear(reports, ReportsRead);
        if (newest.Count == 0)
            return null;

        var offsets = newest.Select(Offset).Distinct().ToList();
        if (offsets.Count != 1)
            return null;

        return offsets[0] switch
        {
            0 => 0,
            -1 when newest.All(report => EndsEarlyInTheYear(report.PeriodEnd)) => -1,
            _ => null,
        };
    }

    /// <summary>
    /// The naming at least five of the newest seven fiscal years carry, the newest two among them;
    /// null when those years are not seven in a row, or when any of them carries a year that is
    /// neither the one it ends in nor the one before. This reading only corroborates another
    /// source and never settles the stored naming alone: replayed on past filings, it once named a
    /// company with a March year end for the year it starts in on six agreeing mistyped reports.
    /// </summary>
    public static int? ReadMajority(IEnumerable<AnnualReportFiscalYear> reports)
    {
        var newest = NewestByFiscalYear(reports, MajorityReportsRead);
        if (
            newest.Count < MajorityReportsRead
            || newest[0].StoredFiscalYear - newest[^1].StoredFiscalYear != MajorityReportsRead - 1
        )
            return null;

        var offsets = newest.Select(Offset).ToList();
        var naming = offsets[0];
        if (
            offsets.Any(offset => offset is not (0 or -1))
            || offsets[1] != naming
            || offsets.Count(offset => offset == naming) < MajorityReportsAgreeing
        )
            return null;

        return naming == 0 || newest.All(report => EndsEarlyInTheYear(report.PeriodEnd))
            ? naming
            : null;
    }

    // One report a fiscal year, newest year first: a year filed twice counts once, by its newest filing.
    private static List<AnnualReportFiscalYear> NewestByFiscalYear(
        IEnumerable<AnnualReportFiscalYear> reports,
        int years
    ) =>
        reports
            .GroupBy(report => report.StoredFiscalYear)
            .Select(year =>
                year.OrderByDescending(report => report.Filed)
                    .ThenByDescending(report => report.Accession, StringComparer.Ordinal)
                    .First()
            )
            .OrderByDescending(report => report.StoredFiscalYear)
            .Take(years)
            .ToList();

    private static int Offset(AnnualReportFiscalYear report) =>
        report.SecFiscalYear - report.StoredFiscalYear;

    // A 52/53-week year closing in a month's first week belongs to the month before, so a year
    // ended April 3 still ends in March and one ended January 3 ends in December.
    private static bool EndsEarlyInTheYear(DateOnly periodEnd)
    {
        var month =
            periodEnd.Day <= FirstWeekDays
                ? periodEnd.AddDays(-periodEnd.Day).Month
                : periodEnd.Month;
        return month <= LastEarlyYearEndMonth;
    }
}
