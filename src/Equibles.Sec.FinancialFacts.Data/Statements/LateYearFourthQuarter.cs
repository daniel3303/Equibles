using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The fourth quarter of a year read from a late filing, at a company whose fiscal years are placed by
/// its own annual reports (<see cref="EquityIssuer.FiscalYearsFromReports"/>). A figure a later report
/// repeats for an earlier year stands in that year there, while the quarters beside it keep the label of
/// the filing that states them. A year known only that way can meet quarters of another year's filings,
/// on another basis, so its fourth quarter shows only from rows that carry the year's own label.
/// </summary>
public static class LateYearFourthQuarter
{
    // An annual report is filed within months of its year end; one filed after this states the year as a
    // comparative.
    private const int OwnReportWithinDays = 400;

    /// <summary>
    /// The worked-out fourth quarters a series holds back: those of a late year with a subtracted figure
    /// under another year's label.
    /// </summary>
    /// <param name="facts">The line's facts, its worked-out quarters among them.</param>
    /// <param name="shownYear">The annual figure the reader shows from one fiscal year's rows.</param>
    public static HashSet<FinancialFact> Withheld(
        IReadOnlyCollection<FinancialFact> facts,
        Func<IEnumerable<FinancialFact>, FinancialFact> shownYear
    ) =>
        facts
            .Where(IsUnderAnotherLabel)
            .GroupBy(fourth => fourth.FiscalYear)
            .Where(year => IsLate(year.Key, facts, shownYear))
            .SelectMany(year => year)
            .ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Whether the annual figure shown for a fiscal year comes from a filing made too late to be the
    /// year's own report, or the year shows none.
    /// </summary>
    internal static bool IsLate(
        int fiscalYear,
        IReadOnlyCollection<FinancialFact> facts,
        Func<IEnumerable<FinancialFact>, FinancialFact> shownYear
    ) =>
        shownYear(
            facts.Where(f =>
                f.FiscalYear == fiscalYear && f.FiscalPeriod == SecFiscalPeriod.FullYear
            )
        )
            is not { } shown
        || shown.FiledDate.DayNumber - shown.PeriodEnd.DayNumber > OwnReportWithinDays;

    // WorkedOutFrom names the year first, then what was taken off it.
    private static bool IsUnderAnotherLabel(FinancialFact fact) =>
        fact.FiscalPeriod == SecFiscalPeriod.Q4
        && fact.WorkedOutFrom is [_, .. var subtracted]
        && subtracted.Any(source => source.FiscalYear != fact.FiscalYear);
}
