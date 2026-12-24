using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Which changes of one issuer's series compare two measures, and why. The one place a reader asks before
/// it sets a figure against an earlier year's. A change over several years is asked of its own two ends:
/// allowed changes year by year do not add up to an allowed one.
/// </summary>
/// <param name="series">The whole series as shown, before any cut by date or number of rows, so a row's answer does not depend on which others are shown.</param>
/// <param name="totals">The weighed revenue verdict; <see cref="ComparableRevenueTotals.None"/> for every other line.</param>
/// <param name="breaks">The years <see cref="RestatedYearBreaks.Find"/> gives.</param>
public sealed class ChangeRefusals(
    IReadOnlyCollection<FinancialFact> series,
    ComparableRevenueTotals totals,
    IReadOnlyCollection<FinancialFact> breaks
)
{
    public static readonly ChangeRefusals None = new([], ComparableRevenueTotals.None, []);

    private readonly bool _refusesNothing = totals.Claims.Count == 0 && breaks.Count == 0;

    /// <summary>
    /// Why <paramref name="row"/> may not be set against the same fiscal period
    /// <paramref name="yearsBack"/> years earlier in the same unit; null where it may, and where the
    /// series states no such period.
    /// </summary>
    public ChangeRefusal? Against(FinancialFact row, int yearsBack)
    {
        if (_refusesNothing)
            return null;
        // Two spans can carry one year's label; a reader may set the row against either.
        return series
            .Where(f =>
                f.FiscalYear == row.FiscalYear - yearsBack
                && f.FiscalPeriod == row.FiscalPeriod
                && f.Unit == row.Unit
            )
            .Select(earlier => Between(row, earlier))
            .FirstOrDefault(refusal => refusal != null);
    }

    private ChangeRefusal? Between(FinancialFact row, FinancialFact earlier) =>
        !totals.Comparable(row, earlier) ? ChangeRefusal.RevenuePartBesideProvenTotal
        // Quarters stay on their own reports, so only a year's change can cross a restated one.
        : row.FiscalPeriod == SecFiscalPeriod.FullYear
        && breaks.Any(year =>
            year.Unit == row.Unit
            && year.PeriodEnd > earlier.PeriodEnd
            && year.PeriodEnd <= row.PeriodEnd
        )
            ? ChangeRefusal.YearRestatedByLaterReport
        : null;
}
