using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// A standalone revenue statement can subtract a proven nine months even when the first two
/// quarters disagree with the half. A history must still add up to its displayed quarters.
/// </summary>
internal static class StatementNineMonths
{
    internal static FinancialFact Correct(
        FinancialFact fourth,
        List<FinancialFact> own,
        IReadOnlyCollection<FinancialFact> vintages,
        IReadOnlyCollection<FinancialFact> removed,
        RevenueTotals totals
    )
    {
        if (
            fourth.AsFirstFiled
            || fourth.WorkedOutFrom is not [var year, var first, var second, var third] sources
            || third.Value == 0m
            || totals is { Claims.Count: > 0 } and not ComparableRevenueTotals
        )
            return fourth;

        bool OnLine(FinancialFact f) =>
            f.EquityIssuerId == year.EquityIssuerId
            && f.FinancialConceptId == year.FinancialConceptId
            && f.Unit == year.Unit
            && f.DimensionsKey == year.DimensionsKey
            && f.PeriodType == FactPeriodType.Duration
            && StatementQuarterDerivation.OneBasis(f, year)
            && !f.AsFirstFiled
            && f.WorkedOutFrom == null
            && !string.IsNullOrEmpty(f.AccessionNumber)
            && FinancialFactSourcePriority.Rank(f.Form, f.PeriodStart, f.PeriodEnd) == 0;

        if (sources.Any(f => !OnLine(f) || f.FiledDate > year.FiledDate))
            return fourth;
        var line = own.Where(OnLine).ToList();
        var cumulative = line.FindAll(f => f.PeriodStart == year.PeriodStart);
        var halves = cumulative.FindAll(f => f.PeriodEnd == second.PeriodEnd);
        var totalsToDate = cumulative.FindAll(f => f.PeriodEnd == third.PeriodEnd);
        // Nine months sometimes repeats the half with the wrong end date. Require a separately
        // stated third quarter in that very filing and independent reports of the same half.
        if (
            halves.Select(f => f.AccessionNumber).Distinct().Count() < 2
            || halves.Any(f => f.Value != halves[0].Value || f.FiledDate > third.FiledDate)
            || halves[0].Value <= 0m
            || second.PeriodEnd.DayNumber - year.PeriodStart.DayNumber
                is < FiscalPeriodSpanDays.MinHalfYear
                    or > FiscalPeriodSpanDays.MaxHalfYear
            || third.PeriodEnd.DayNumber - year.PeriodStart.DayNumber
                is < FiscalPeriodSpanDays.MinNineMonths
                    or > FiscalPeriodSpanDays.MaxNineMonths
            || totalsToDate.MaxBy(f => f.FiledDate) is not { } nine
            || nine.AccessionNumber != third.AccessionNumber
            || nine.FiledDate != third.FiledDate
            || nine.Value != halves[0].Value + third.Value
            // Figures rounded one by one can miss their total without any report disagreeing. Only the
            // three compared here say how far they were rounded.
            || Math.Abs(first.Value + second.Value - halves[0].Value)
                <= 2m
                    * new[] { first, second, halves[0] }.Min(f =>
                        GrossProfitMistag.RoundingUnit(f.Value)
                    )
            || nine.Value <= 0m
            || nine.Value >= year.Value
            || totalsToDate.Any(f => f.Value != nine.Value)
            || cumulative.Any(f => f.PeriodEnd == year.PeriodEnd && f.Value != year.Value)
            // The result is made of these two. The half and the quarters only have to add up.
            || (totals as ComparableRevenueTotals)?.Comparable([year, nine]) == false
        )
            return fourth;

        // A figure taken out of the series may still show a change of basis.
        var versions = FiledFactVersion.OnePerFigure([
            .. line,
            .. vintages.Where(OnLine),
            .. removed.Where(OnLine),
        ]);
        if (
            sources
                .Append(nine)
                .Concat(halves)
                .Any(f =>
                    versions.Count(v =>
                        v.PeriodStart == f.PeriodStart
                        && v.PeriodEnd == f.PeriodEnd
                        && v.FiledDate == f.FiledDate
                    ) != 1
                )
            || FilingVintage.Refuses(
                new FiledFactVersion(year),
                [
                    new FiledFactVersion(nine),
                    new FiledFactVersion(third),
                    new FiledFactVersion(halves[0]),
                ],
                versions
            )
        )
            return fourth;

        return DerivedFourthQuarter.Remainder(
            year,
            fourth.PeriodStart,
            [year, nine],
            new FourthQuarterReading(year)
        );
    }
}
