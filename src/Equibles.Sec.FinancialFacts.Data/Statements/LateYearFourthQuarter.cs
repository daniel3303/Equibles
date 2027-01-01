using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The fourth quarter of a year known only as a comparative, at a company whose fiscal years are placed
/// by its own annual reports (<see cref="EquityIssuer.FiscalYearsFromReports"/>). A figure a later report
/// states for an earlier year stands in that year there, while the quarters beside it keep the label of
/// the filing that states them. Where the year's own report does not state the line, those quarters can
/// belong to another year's filings, on another basis, so the fourth quarter shows only from rows that
/// carry the year's own label.
/// </summary>
public static class LateYearFourthQuarter
{
    // As ReportedFiscalPeriodResolver: two dates this close name one fiscal year end.
    private const int SameYearEndDays = 14;

    /// <summary>
    /// The worked-out fourth quarters a series holds back: those of a year without its own report, with a
    /// subtracted figure under another year's label.
    /// </summary>
    /// <param name="shown">The series, its worked-out quarters among them.</param>
    /// <param name="stated">Every fact of the line, the versions the series does not show included.</param>
    public static HashSet<FinancialFact> Withheld(
        IReadOnlyCollection<FinancialFact> shown,
        IReadOnlyCollection<FinancialFact> stated
    ) => Withheld(shown, Keeping(stated));

    internal static HashSet<FinancialFact> Withheld(
        IReadOnlyCollection<FinancialFact> shown,
        Func<FinancialFact, bool> keeping
    ) =>
        shown
            .Where(fourth => !keeping(fourth))
            .ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);

    internal static Func<FinancialFact, bool> Keeping(IReadOnlyCollection<FinancialFact> stated)
    {
        List<DateOnly> reported = null;
        return fourth =>
            !IsUnderAnotherLabel(fourth)
            || HasOwnReport(fourth.PeriodEnd, reported ??= ReportedYearEnds(stated));
    }

    /// <summary>
    /// The year ends the line's annual reports cover: the latest full year each one states. A quarterly or
    /// current report can state a trailing or prior year, which makes it no year's own report.
    /// </summary>
    internal static List<DateOnly> ReportedYearEnds(IEnumerable<FinancialFact> facts) =>
        [
            .. facts
                .Where(f =>
                    f.PeriodType == FactPeriodType.Duration
                    && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber
                        is >= FiscalPeriodSpanDays.MinAnnual
                            and <= FiscalPeriodSpanDays.MaxAnnual
                    && !StatementQuarterDerivation.IsDerived(f)
                    && FinancialFactSourcePriority.IsAnnualPeriodicForm(f.Form)
                )
                .GroupBy(f => f.AccessionNumber)
                .Select(filing => filing.Max(f => f.PeriodEnd))
                .Distinct(),
        ];

    internal static bool HasOwnReport(DateOnly yearEnd, List<DateOnly> reportedYearEnds) =>
        reportedYearEnds.Exists(end =>
            Math.Abs(end.DayNumber - yearEnd.DayNumber) <= SameYearEndDays
        );

    // WorkedOutFrom names the year first, then what was taken off it.
    private static bool IsUnderAnotherLabel(FinancialFact fact) =>
        fact.FiscalPeriod == SecFiscalPeriod.Q4
        && fact.WorkedOutFrom is { } sources
        && sources.Skip(1).Any(source => source.FiscalYear != fact.FiscalYear);
}
