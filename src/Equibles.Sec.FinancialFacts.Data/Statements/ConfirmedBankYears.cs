using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The years a bank's annual reports state only as net interest income and noninterest income, while its quarterly
/// reports of the same year tag a revenue total. The fold leaves such a year empty, since it adds sums only to a year
/// without revenue. WSFS tags revenue in its reports for the first two quarters of 2023 and none for the year, which three
/// annual reports state as 725.103 million and 289.871 million.
/// <para>
/// The sum fills the year alone. It says nothing of the quarters, whose tags can be another measure.
/// </para>
/// </summary>
internal static class ConfirmedBankYears
{
    /// <summary>The sums of the years nothing shown or left out stands for.</summary>
    /// <param name="facts">What the reading keeps.</param>
    /// <param name="withheld">The years it leaves out: one of them stays empty.</param>
    /// <param name="confirm">The sum as the newest reports still state it, or null.</param>
    /// <param name="asOriginallyReported">Takes the first report that states both lines, by itself.</param>
    public static List<FinancialFact> Missing(
        IReadOnlyCollection<FinancialFact> facts,
        IEnumerable<FinancialFact> withheld,
        IReadOnlyCollection<FinancialFact> interest,
        IReadOnlyCollection<FinancialFact> other,
        Func<FinancialFact, FinancialFact> confirm,
        bool asOriginallyReported
    )
    {
        if (interest.Count == 0 || other.Count == 0)
            return [];
        var lines = interest.Concat(other).ToList();
        var taken = facts.Concat(withheld).Where(IsYear).ToList();
        // A report stamps its comparatives with its own year, so only the last twelve months under a stamp are that year.
        var lastEnd = lines
            .Concat(taken)
            .Where(IsYear)
            .GroupBy(f => (f.EquityIssuerId, f.Unit, f.FiscalYear))
            .ToDictionary(year => year.Key, year => year.Max(f => f.PeriodEnd));
        return
        [
            .. BankTopLine
                .Sums(interest, other)
                .Where(IsReportedYear)
                .GroupBy(RevenuePeriod.Of)
                .Select(span => Read([.. span]))
                .OfType<FinancialFact>()
                .GroupBy(sum => (sum.EquityIssuerId, sum.Unit, sum.FiscalYear))
                .Select(OneSpan)
                .OfType<FinancialFact>()
                .Where(sum =>
                    lastEnd[(sum.EquityIssuerId, sum.Unit, sum.FiscalYear)].DayNumber
                        - sum.PeriodEnd.DayNumber
                        <= 1
                    && !taken.Exists(f =>
                        f.EquityIssuerId == sum.EquityIssuerId
                        && f.Unit == sum.Unit
                        && (
                            f.FiscalYear == sum.FiscalYear
                            || RevenuePeriod.Of(f).IsSamePeriodAs(RevenuePeriod.Of(sum))
                        )
                    )
                ),
        ];

        FinancialFact Read(List<FinancialFact> versions)
        {
            // The year's own report has the smallest stamp of its dates; every later one repeats it under its own.
            var stamp = versions.Min(f => f.FiscalYear);
            var shown = asOriginallyReported
                ? versions
                    .Select(OfOwnFiling)
                    .Where(IsConfirmed)
                    .OrderBy(f => f.FiledDate)
                    .ThenBy(f => f.AccessionNumber, StringComparer.Ordinal)
                    .FirstOrDefault()
                : confirm(versions.Find(f => f.FiscalYear == stamp));
            return !IsConfirmed(shown) ? null
                : shown.FiscalYear == stamp ? shown
                : shown.Restamped(stamp, SecFiscalPeriod.FullYear);
        }

        FinancialFact OfOwnFiling(FinancialFact sum)
        {
            var column = new BankSumEvidence.Column(sum);
            return FiledBankRevenue.Confirm(
                sum,
                lines.Where(f => new BankSumEvidence.Column(f) == column),
                sum.BankParts.NetInterestIncome.FinancialConceptId,
                sum.BankParts.NoninterestIncome.FinancialConceptId
            );
        }
    }

    // Reports can date one year a day apart. Two different years under one stamp name neither.
    private static FinancialFact OneSpan(IEnumerable<FinancialFact> year)
    {
        var sums = year.OrderBy(f => f.FiledDate)
            .ThenBy(f => f.AccessionNumber, StringComparer.Ordinal)
            .ToList();
        return
            sums.TrueForAll(f => RevenuePeriod.Of(f).IsSamePeriodAs(RevenuePeriod.Of(sums[0])))
            && sums.TrueForAll(f => f.Value == sums[0].Value)
            ? sums[0]
            : null;
    }

    private static bool IsYear(FinancialFact fact) =>
        fact.FiscalPeriod == SecFiscalPeriod.FullYear
        && fact.PeriodType == FactPeriodType.Duration
        && fact.DimensionsKey == ""
        && new BankSumEvidence.Column(fact).IsYear;

    private static bool IsReportedYear(FinancialFact fact) =>
        IsYear(fact)
        && fact.Value > 0m
        && CurrencyUnits.IsCurrency(fact.Unit)
        && FiledBankRevenue.IsFiled(fact)
        && FinancialFactSourcePriority.IsAnnualPeriodicForm(fact.Form)
        && fact.FiledDate >= fact.PeriodEnd;

    // Both lines have to come from one report: a sum that other evidence proves across two has rules of its own.
    private static bool IsConfirmed(FinancialFact sum) =>
        sum?.BankParts is { IsStated: false, IsVerifiedNegative: false } parts
        && IsReportedYear(sum)
        && new BankSumEvidence.Column(parts.NetInterestIncome) == new BankSumEvidence.Column(sum)
        && new BankSumEvidence.Column(parts.NoninterestIncome) == new BankSumEvidence.Column(sum)
        && parts.NetInterestIncome.DocumentId == parts.NoninterestIncome.DocumentId
        && StatementQuarterDerivation.OneBasis(parts.NetInterestIncome, parts.NoninterestIncome);
}
