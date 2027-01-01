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
/// <param name="reports">The line's facts as filed, every fiscal stamp included: what lets a fourth quarter as first filed be set against another year's. Without them it never is.</param>
public sealed class ChangeRefusals(
    IReadOnlyCollection<FinancialFact> series,
    ComparableRevenueTotals totals,
    IReadOnlyCollection<FinancialFact> breaks,
    IReadOnlyCollection<FinancialFact> reports = null
)
{
    public static readonly ChangeRefusals None = new([], ComparableRevenueTotals.None, []);

    /// <summary>Effective dates that separate counts kept on their own historical share bases.</summary>
    public IReadOnlyCollection<DateOnly> ShareBasisChanges { get; init; } = [];

    /// <summary>The selected annual bank revenue basis, using the same evidence as the series.</summary>
    public Func<FinancialFact, BankRevenueBasis?> AnnualRevenueBasis { get; init; }

    /// <summary>
    /// What a bank's filings prove of its annual totals. Given, it decides instead of <see cref="AnnualRevenueBasis"/>,
    /// and also refuses a change whose two ends nothing confirms to be one measure.
    /// </summary>
    public BankAnnualMeasures AnnualMeasures { get; init; }

    private readonly bool _refusesNothing =
        totals.Claims.Count == 0
        && breaks.Count == 0
        && !series.Any(f => f.AsFirstFiled || BankSumProof.IsVerifiedNegativeRevenue(f));

    /// <summary>
    /// Why <paramref name="row"/> may not be set against the same fiscal period
    /// <paramref name="yearsBack"/> years earlier in the same unit; null where it may, and where the
    /// series states no such period.
    /// </summary>
    public ChangeRefusal? Against(FinancialFact row, int yearsBack)
    {
        if (
            _refusesNothing
            && ShareBasisChanges.Count == 0
            && (
                row.FiscalPeriod != SecFiscalPeriod.FullYear
                || AnnualRevenueBasis == null && AnnualMeasures == null
            )
        )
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
        BankSumProof.IsVerifiedNegativeRevenue(row)
        || BankSumProof.IsVerifiedNegativeRevenue(earlier)
            ? ChangeRefusal.VerifiedNegativeBankRevenue
        : ChangesAnnualRevenueBasis(row, earlier) ? ChangeRefusal.BankRevenueBasisChanged
        : ShareBasisChanges.Any(day => day > earlier.PeriodEnd && day <= row.PeriodEnd)
            ? ChangeRefusal.ShareBasisChanged
        : !totals.Comparable(row, earlier) ? ChangeRefusal.RevenuePartBesideProvenTotal
        // Quarters stay on their own reports, so only a year's change can cross a restated one.
        : row.FiscalPeriod == SecFiscalPeriod.FullYear
        && breaks.Any(year =>
            year.Unit == row.Unit
            && year.PeriodEnd > earlier.PeriodEnd
            && year.PeriodEnd <= row.PeriodEnd
        )
            ? ChangeRefusal.YearRestatedByLaterReport
        : (row.AsFirstFiled || earlier.AsFirstFiled) && !OneReportStates(row, earlier)
            ? ChangeRefusal.FourthQuarterAsFirstFiled
        // Last, since every reason above is a proven one.
        : HasUnconfirmedRevenueBasis(row, earlier) ? ChangeRefusal.BankRevenueBasisUnconfirmed
        : null;

    private bool HasUnconfirmedRevenueBasis(FinancialFact row, FinancialFact earlier) =>
        row.FiscalPeriod == SecFiscalPeriod.FullYear
        && AnnualMeasures?.Compare(row, earlier) == BankMeasureComparison.Unconfirmed;

    private bool ChangesAnnualRevenueBasis(FinancialFact row, FinancialFact earlier) =>
        row.FiscalPeriod == SecFiscalPeriod.FullYear
        && row.EquityIssuerId == earlier.EquityIssuerId
        && (
            AnnualMeasures != null
                ? AnnualMeasures.Compare(row, earlier) == BankMeasureComparison.Changed
                : AnnualRevenueBasis?.Invoke(row) is { } basis
                    && AnnualRevenueBasis(earlier) is { } previous
                    && basis != previous
        );

    // Whether one annual report states both years at the figures the two fourth quarters come from: then
    // they stand on one basis, whichever report first filed them.
    private bool OneReportStates(FinancialFact row, FinancialFact earlier)
    {
        var years = YearsBehind(row);
        var before = YearsBehind(earlier);
        return AnnualReports()
            .GroupBy(f => f.AccessionNumber)
            .Any(report => report.Any(IsOneOf(years)) && report.Any(IsOneOf(before)));

        static Func<FinancialFact, bool> IsOneOf(List<FinancialFact> years) =>
            stated =>
                years.Exists(year =>
                    year.Unit == stated.Unit
                    && year.PeriodStart == stated.PeriodStart
                    && year.PeriodEnd == stated.PeriodEnd
                    && FilingVintage.Agree(year.Value, stated.Value)
                );
    }

    // The year a worked-out quarter was taken from, or the year beside a stated one in its own filing.
    private List<FinancialFact> YearsBehind(FinancialFact quarter) =>
        quarter.WorkedOutFrom is [var year, ..]
            ? [year]
            : AnnualReports()
                .Where(f =>
                    f.AccessionNumber == quarter.AccessionNumber
                    && f.Unit == quarter.Unit
                    && f.PeriodEnd == quarter.PeriodEnd
                )
                .ToList();

    private IEnumerable<FinancialFact> AnnualReports() =>
        (reports ?? []).Where(f =>
            f.PeriodType == FactPeriodType.Duration
            && !string.IsNullOrEmpty(f.AccessionNumber)
            && FinancialFactSourcePriority.IsAnnualPeriodicForm(f.Form)
            && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber
                is >= FiscalPeriodSpanDays.MinAnnual
                    and <= FiscalPeriodSpanDays.MaxAnnual
        );
}
