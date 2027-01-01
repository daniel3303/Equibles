using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The fourth quarter of a series that shows a fiscal year and its first three quarters but no
/// fourth: the year less those three rows. It is worked out from the rows the series shows, so the
/// four quarters add up to the year beside them, unless a caller asks for a restated year's quarter as
/// first filed (<see cref="FirstFiledFourthQuarter"/>). The rows can carry different tags of one
/// alias, but one concept must state the shown year and each of the three shown quarters
/// (<see cref="FourthQuarterProof"/>): an alias's tags can be different measures (a total and a slice
/// of it), while after a tag switch the year shows under the new tag and its quarters only under the
/// old one, which states the same year.
/// </summary>
public static class DerivedFourthQuarter
{
    /// <summary>
    /// The picked rows plus each fourth quarter they imply; <paramref name="stated"/> is every fact
    /// the rows were picked from, every version and fiscal stamp included. Without it the picked rows
    /// alone must prove the remainder. <paramref name="totals"/> refuses a remainder between a proven
    /// revenue total and a part of it (<see cref="ComparableRevenueTotals.Comparable(IEnumerable{FinancialFact})"/>).
    /// <paramref name="firstFiled"/> reads the quarter of a year restated without its quarters as first
    /// filed, marked <see cref="FinancialFact.AsFirstFiled"/>, where the company's release allows it; that one
    /// adds up with the three quarters to the year first filed, not to the one shown. A quarter worked out
    /// without it stays and is at most labelled (<see cref="FirstFiledReleaseChecks.TakesOver"/>).
    /// <paramref name="laterReports"/> is as
    /// <see cref="FourthQuarterProof.Read"/> takes it, and so is <paramref name="removed"/>.
    /// <paramref name="bankPeriods"/> (<see cref="BankSumProof.Periods"/>) adds the quarter of a bank whose filings
    /// date the year and its quarters a day apart, where they prove it
    /// (<see cref="FourthQuarterProof.ReadBankPeriods"/>); without it such a year has none.
    /// </summary>
    public static List<FinancialFact> Append(
        IReadOnlyCollection<FinancialFact> picked,
        bool rejectNegative,
        IReadOnlyCollection<FinancialFact> stated = null,
        ComparableRevenueTotals totals = null,
        FirstFiledReleaseChecks firstFiled = null,
        IReadOnlyCollection<FinancialFact> laterReports = null,
        IReadOnlyCollection<FinancialFact> removed = null,
        BankPeriodEvidence bankPeriods = null
    ) =>
        Append(
            picked,
            rejectNegative,
            stated,
            totals,
            firstFiled,
            laterReports,
            removed,
            bankPeriods,
            keeping: null
        );

    internal static List<FinancialFact> Append(
        IReadOnlyCollection<FinancialFact> picked,
        bool rejectNegative,
        IReadOnlyCollection<FinancialFact> stated,
        ComparableRevenueTotals totals,
        FirstFiledReleaseChecks firstFiled,
        IReadOnlyCollection<FinancialFact> laterReports,
        IReadOnlyCollection<FinancialFact> removed,
        BankPeriodEvidence bankPeriods,
        Func<FinancialFact, bool> keeping
    )
    {
        var result = picked.ToList();
        foreach (var year in picked.Where(IsYear))
        {
            if (
                RowsOf(year, picked) is not { } rows
                || totals?.Comparable([year, .. rows]) == false
            )
                continue;
            if (!Chains(year, rows))
            {
                if (
                    FourthQuarterProof.ReadBankPeriods(
                        year,
                        rows,
                        stated ?? picked,
                        bankPeriods,
                        removed,
                        totals
                    ) is
                    { } matched
                )
                {
                    var bank = Remainder(
                        year,
                        rows[2].PeriodEnd.AddDays(1),
                        matched.Sources,
                        matched
                    );
                    if (!rejectNegative || bank.Value >= 0m)
                        result.Add(bank);
                }
                continue;
            }
            List<FinancialFact> versions = [.. stated ?? [], .. rows, year];
            FinancialFact Read(FirstFiledReleaseChecks checks) =>
                Fourth(year, rows, versions, rejectNegative, checks, laterReports, removed, totals);
            var quarter = Read(null);
            // A candidate the series will hold back cannot displace an eligible ordinary quarter.
            if (
                firstFiled != null
                && Read(firstFiled) is { AsFirstFiled: true } first
                && keeping?.Invoke(first) != false
                && firstFiled.TakesOver(first, quarter)
            )
                quarter = first;
            if (quarter != null)
                result.Add(quarter);
        }
        return result;
    }

    /// <summary>
    /// The quarter as first filed of the one year in <paramref name="picked"/>, or null, for a caller that weighs it
    /// against its own quarter (<see cref="FirstFiledReleaseChecks.TakesOver"/>). The shown year is none of the
    /// figures it comes from, so <paramref name="totals"/> compares those and not the year.
    /// </summary>
    internal static FinancialFact AsFirstFiled(
        IReadOnlyCollection<FinancialFact> picked,
        bool rejectNegative,
        IReadOnlyCollection<FinancialFact> stated,
        ComparableRevenueTotals totals,
        FirstFiledReleaseChecks firstFiled,
        IReadOnlyCollection<FinancialFact> laterReports,
        IReadOnlyCollection<FinancialFact> removed
    ) =>
        picked.SingleOrDefault(IsYear) is { } year
        && QuartersOf(year, picked) is { } rows
        && Fourth(
            year,
            rows,
            [.. stated, .. rows, year],
            rejectNegative,
            firstFiled,
            laterReports,
            removed,
            totals
        )
            is { AsFirstFiled: true } first
        && totals?.Comparable(first.WorkedOutFrom) != false
            ? first
            : null;

    // The three quarters a year shows back to back from its first day, or null where they leave no fourth to work out.
    private static List<FinancialFact> QuartersOf(
        FinancialFact year,
        IReadOnlyCollection<FinancialFact> picked
    ) => RowsOf(year, picked) is { } rows && Chains(year, rows) ? rows : null;

    // The same three whatever days their dates leave out.
    private static List<FinancialFact> RowsOf(
        FinancialFact year,
        IReadOnlyCollection<FinancialFact> picked
    )
    {
        var rows = picked
            .Where(f =>
                f != year
                && f.PeriodType == FactPeriodType.Duration
                && f.Unit == year.Unit
                && f.PeriodStart >= year.PeriodStart
                && f.PeriodEnd <= year.PeriodEnd
                && Span(f) <= FiscalPeriodSpanDays.MaxQuarter
            )
            .OrderBy(f => f.PeriodStart)
            .ToList();
        // A quarter already ending with the year, under any tag, is a reported fourth quarter.
        return
            rows.Count == 3
            && rows[2].PeriodEnd < year.PeriodEnd
            && rows.All(f => StatementQuarterDerivation.OneBasis(f, year))
            && year.PeriodEnd.DayNumber - rows[2].PeriodEnd.DayNumber - 1
                is >= FiscalPeriodSpanDays.MinQuarter
                    and <= FiscalPeriodSpanDays.MaxQuarter
            ? rows
            : null;
    }

    // Null where nothing proves the quarter, or the line cannot be below zero and the remainder is.
    private static FinancialFact Fourth(
        FinancialFact year,
        List<FinancialFact> rows,
        List<FinancialFact> versions,
        bool rejectNegative,
        FirstFiledReleaseChecks checks,
        IReadOnlyCollection<FinancialFact> laterReports,
        IReadOnlyCollection<FinancialFact> removed,
        ComparableRevenueTotals totals
    )
    {
        var reading = FourthQuarterProof.Read(
            year,
            rows,
            versions,
            checks,
            laterReports,
            removed,
            totals
        );
        if (reading == null)
            return null;
        List<FinancialFact> sources =
            reading.FirstFiled is { } first
                ? [first.Year.Fact, .. first.Subtracted.Select(period => period.Fact)]
            : reading.ConfirmedNineMonths is { } confirmed ? [reading.Witness, confirmed]
            : [year, .. rows];
        var fourth = Remainder(year, rows[2].PeriodEnd.AddDays(1), sources, reading);
        return rejectNegative && fourth.Value < 0m ? null : fourth;
    }

    /// <summary>
    /// Whether the row is a year less the nine months a later filing confirmed
    /// (<see cref="FourthQuarterReading.ConfirmedNineMonths"/>), not less three quarters.
    /// </summary>
    internal static bool IsConfirmed(FinancialFact row) =>
        row is { FiscalPeriod: SecFiscalPeriod.Q4, AsFirstFiled: false, BankPeriods: null }
        && row.WorkedOutFrom is [var year, var nineMonths]
        && nineMonths.PeriodStart == year.PeriodStart
        && nineMonths.PeriodEnd < row.PeriodStart;

    // A filed total less quarters added up from a bank's two lines: what makes them one measure is that the total is
    // the year's own sum (BankAnnualBasis).
    private static bool RestsOnABanksSum(FinancialFact row) =>
        row is { FiscalPeriod: SecFiscalPeriod.Q4, AsFirstFiled: false }
        && row.WorkedOutFrom is [var year, ..] sources
        && year.FinancialConceptId != BankTopLine.ConceptId
        && sources.Any(part => part.FinancialConceptId == BankTopLine.ConceptId);

    /// <summary>
    /// <paramref name="rows"/> without each fourth quarter that holds only beside the figure its year is shown at,
    /// once that year shows another one, for a reader that replaces years after the quarters are worked out
    /// (<see cref="LaterReportRevenue"/>, a host's annual reading). A confirmed quarter's others were restated after
    /// that year's report, a total that is a bank's sum says nothing of the one that replaced it, and a filing that
    /// proves a bank's dates proves them for the shown figure alone, so unlike an ordinary fourth quarter none of them
    /// belongs to a report of its own.
    /// </summary>
    public static List<FinancialFact> WithoutReplacedYears(
        IReadOnlyCollection<FinancialFact> rows
    ) =>
        [
            .. rows.Where(row =>
                !IsConfirmed(row) && !RestsOnABanksSum(row) && row.BankPeriods == null
                || rows.Any(year =>
                    IsYear(year)
                    && year.PeriodEnd == row.PeriodEnd
                    && year.Unit == row.Unit
                    && year.Value == row.WorkedOutFrom[0].Value
                )
            ),
        ];

    internal static FinancialFact Remainder(
        FinancialFact year,
        DateOnly start,
        IReadOnlyList<FinancialFact> sources,
        FourthQuarterReading reading
    ) =>
        new()
        {
            EquityIssuerId = year.EquityIssuerId,
            FinancialConceptId = year.FinancialConceptId,
            Unit = year.Unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = year.PeriodEnd,
            Value = sources[0].Value - sources.Skip(1).Sum(f => f.Value),
            FiscalYear = year.FiscalYear,
            FiscalPeriod = SecFiscalPeriod.Q4,
            FiledDate =
                reading.BankPeriods is { } match && match.KnownFrom > sources.Max(f => f.FiledDate)
                    ? match.KnownFrom
                    : sources.Max(f => f.FiledDate),
            DimensionsKey = year.DimensionsKey,
            // A statement-table year stays apart from tagged figures downstream.
            Source = reading.Witness.Source,
            WorkedOutFrom = sources,
            AsFirstFiled = reading.FirstFiled != null,
            BankPeriods = reading.BankPeriods,
        };

    private static bool IsYear(FinancialFact fact) =>
        fact.FiscalPeriod == SecFiscalPeriod.FullYear
        && fact.PeriodType == FactPeriodType.Duration
        && Span(fact) is >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual;

    // The year's first, second and third quarters, back to back from its first day.
    private static bool Chains(FinancialFact year, List<FinancialFact> quarters)
    {
        SecFiscalPeriod[] order = [SecFiscalPeriod.Q1, SecFiscalPeriod.Q2, SecFiscalPeriod.Q3];
        var expectedStart = year.PeriodStart;
        for (var index = 0; index < quarters.Count; index++)
        {
            var quarter = quarters[index];
            if (
                quarter.FiscalPeriod != order[index]
                || quarter.PeriodStart != expectedStart
                || Span(quarter) < FiscalPeriodSpanDays.MinQuarter
            )
                return false;
            expectedStart = quarter.PeriodEnd.AddDays(1);
        }
        return true;
    }

    private static int Span(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber;
}
