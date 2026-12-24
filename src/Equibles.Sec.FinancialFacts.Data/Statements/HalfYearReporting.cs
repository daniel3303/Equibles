using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Which six-month figures of one issuer are half-years it reported as periods of their own. The
/// importer stamps every six-month flow as a second quarter, the running total of a company with
/// quarters included, so the filings decide. A first half counts where an interim report states it,
/// that report states no quarter of a profit, the line itself has no quarter and no nine months in
/// the fiscal year, and no 10-Q covers the year. It is judged by the evidence given and nothing
/// else, so a reader of a past day passes only what was filed by then.
/// </summary>
public sealed class HalfYearReporting
{
    /// <summary>An issuer whose six-month figures are running totals, or that has none.</summary>
    public static readonly HalfYearReporting None = new([], InterimReportForms.SixKOnly);

    // How far a first half's start may lie from the fiscal year's: a 52/53-week year moves by a few days.
    private const int YearStartToleranceDays = 14;

    // Two versions of one figure further apart than this measure different things.
    private const decimal SameFigureTolerance = 0.005m;

    private static readonly string[] IncomeAliases = ["revenue", "net-interest-income"];
    private static readonly string[] ProfitAliases =
    [
        "net-income",
        "pretax-income",
        "operating-income",
    ];

    /// <summary>The concepts whose figures are the evidence, for the loader.</summary>
    public static readonly IReadOnlyDictionary<
        (FactTaxonomy Taxonomy, string Tag),
        HalfYearEvidenceKind
    > EvidenceConcepts = CollectEvidenceConcepts();

    private readonly InterimReportForms _forms;
    private readonly List<HalfYearEvidence> _income;
    private readonly List<HalfYearEvidence> _discontinued;
    private readonly List<DateOnly> _yearStarts;
    private readonly Dictionary<string, Report> _reports;

    // One interim report: whether it states a quarter of a profit, of the company or of a segment,
    // and where the half-years of its consolidated income lines start.
    private sealed record Report(bool StatesQuarter, HashSet<DateOnly> HalfStarts);

    public HalfYearReporting(
        IReadOnlyCollection<HalfYearEvidence> evidence,
        InterimReportForms forms
    )
    {
        _forms = forms;
        _income = evidence
            .Where(e => e.Kind != HalfYearEvidenceKind.DiscontinuedOperations)
            .ToList();
        _discontinued = evidence
            .Where(e => e.Kind == HalfYearEvidenceKind.DiscontinuedOperations && e.IsConsolidated)
            .ToList();
        _yearStarts = _income
            .Where(e => e.IsConsolidated && IsYear(e.PeriodStart, e.PeriodEnd))
            .SelectMany(e => new[] { e.PeriodStart, e.PeriodEnd.AddDays(1) })
            .Distinct()
            .ToList();
        _reports = _income
            .Where(e => forms.Contains(e.Form))
            .GroupBy(e => e.AccessionNumber)
            .ToDictionary(
                report => report.Key,
                report => new Report(
                    report.Any(e =>
                        e.Kind == HalfYearEvidenceKind.Profit
                        && IsQuarter(e.PeriodStart, e.PeriodEnd)
                    ),
                    report
                        .Where(e => e.IsConsolidated && IsHalf(e.PeriodStart, e.PeriodEnd))
                        .Select(e => e.PeriodStart)
                        .ToHashSet()
                )
            );
        FirstHalfYears = _income
            .Where(e =>
                e.IsConsolidated
                && IsHalf(e.PeriodStart, e.PeriodEnd)
                && ReportsHalf(e.AccessionNumber, e.Form, e.PeriodStart)
                && IsHalfYearly(e.PeriodStart)
            )
            .GroupBy(e => e.FiscalYear)
            .ToDictionary(
                year => year.Key,
                year => year.Select(e => e.PeriodStart).Distinct().Any(StatesQuarterlyProfit)
            );
        StatesOnlyHalfYears =
            FirstHalfYears.Count > 0
            && !_income.Any(e =>
                e.Kind == HalfYearEvidenceKind.Profit
                && e.IsConsolidated
                && IsQuarter(e.PeriodStart, e.PeriodEnd)
            );
    }

    /// <summary>
    /// The fiscal years with a reported first half of an income line, and whether the year has
    /// quarters of a profit too: a reader shows such a year's quarters before its half-years.
    /// </summary>
    public IReadOnlyDictionary<int, bool> FirstHalfYears { get; }

    /// <summary>
    /// Whether the filings on record state half-years and never a quarter of the company's profit, so
    /// that a view of the periods below the year can be named half-yearly. A quarter of revenue alone,
    /// as a trading update gives it, does not count against that.
    /// </summary>
    public bool StatesOnlyHalfYears { get; }

    /// <summary>
    /// Whether the figures can hold a reported half-year at all. A reader asks this before it loads
    /// the evidence, so a company with 10-Qs costs nothing more.
    /// </summary>
    public static bool MayHold(IEnumerable<FinancialFact> facts, InterimReportForms forms) =>
        facts.Any(f => IsConsolidatedHalf(f) && forms.Contains(f.Form));

    /// <summary>
    /// The half-years among one issuer's filed figures, as copies stamped
    /// <see cref="SecFiscalPeriod.H1"/> or <see cref="SecFiscalPeriod.H2"/>: each reported first half
    /// in every version filed, and a second half where a filing states one. Each line, a concept in
    /// one unit, is judged on its own, so pass every figure of the line, not only the half-years.
    /// </summary>
    public IReadOnlyList<FinancialFact> Read(IReadOnlyCollection<FinancialFact> facts)
    {
        var halfYears = new List<FinancialFact>();
        foreach (
            var line in facts
                .Where(f => f.PeriodType == FactPeriodType.Duration && f.DimensionsKey == "")
                .GroupBy(f => (f.FinancialConceptId, f.Unit))
        )
        {
            var figures = line.ToList();
            var halves = figures.Where(IsConsolidatedHalf).ToList();
            foreach (var first in halves.GroupBy(f => f.PeriodStart))
            {
                if (!IsReportedFirstHalf(first.Key, [.. first], figures))
                    continue;

                halfYears.AddRange(
                    first.Select(f => f.Restamped(f.FiscalYear, SecFiscalPeriod.H1))
                );
                // Found by its dates: the importer stamps few second halves, and not all as a fourth quarter.
                var ends = first.Select(f => f.PeriodEnd.AddDays(1)).ToHashSet();
                halfYears.AddRange(
                    halves
                        .Where(f => ends.Contains(f.PeriodStart))
                        .Select(f => f.Restamped(first.First().FiscalYear, SecFiscalPeriod.H2))
                );
            }
        }
        return halfYears;
    }

    /// <summary>
    /// The periods a statement is offered for, newest first: those its figures are stamped with, and
    /// the half-years of the fiscal years that have them.
    /// </summary>
    /// <param name="stamped">The periods the statement's figures are stamped with.</param>
    /// <param name="sixMonthYears">The fiscal years in which the statement has a six-month figure.</param>
    /// <param name="secondHalves">
    /// Offers second halves too: like a fourth quarter, one shows only on request. It is complete once
    /// its fiscal year is on record.
    /// </param>
    public List<(int FiscalYear, SecFiscalPeriod FiscalPeriod)> OfferedPeriods(
        IEnumerable<(int FiscalYear, SecFiscalPeriod FiscalPeriod)> stamped,
        IEnumerable<int> sixMonthYears,
        bool secondHalves
    )
    {
        var periods = stamped.ToHashSet();
        foreach (var year in sixMonthYears.Where(FirstHalfYears.ContainsKey))
        {
            periods.Add((year, SecFiscalPeriod.H1));
            if (secondHalves && periods.Contains((year, SecFiscalPeriod.FullYear)))
                periods.Add((year, SecFiscalPeriod.H2));
        }
        return periods
            .OrderByDescending(p => p.FiscalYear)
            .ThenByDescending(p =>
                ChronologicalRank(p.FiscalPeriod, FirstHalfYears.GetValueOrDefault(p.FiscalYear))
            )
            .ToList();
    }

    /// <summary>
    /// The second half as <paramref name="year"/> less <paramref name="firstHalf"/>, or null where the
    /// two need not measure one thing: another unit, start or accounting basis, a version of either
    /// that says something else, or discontinued operations the year shows and the half did not.
    /// </summary>
    /// <param name="year">The fiscal year as the reader shows it, which a host may state its own way.</param>
    /// <param name="firstHalf">A first half <see cref="Read"/> gave.</param>
    /// <param name="facts">The filed figures the half was picked from.</param>
    /// <param name="rejectNegative">The line cannot be negative, so a remainder below zero proves a mismatch.</param>
    public FinancialFact WorkOutSecondHalf(
        FinancialFact year,
        FinancialFact firstHalf,
        IReadOnlyCollection<FinancialFact> facts,
        bool rejectNegative
    )
    {
        var start = firstHalf.PeriodEnd.AddDays(1);
        if (
            year == null
            || !IsYear(year.PeriodStart, year.PeriodEnd)
            || year.PeriodStart != firstHalf.PeriodStart
            || year.Unit != firstHalf.Unit
            || !CurrencyUnits.IsCurrency(year.Unit)
            || !IsHalf(start, year.PeriodEnd)
            || !StatementQuarterDerivation.OneBasis(year, firstHalf)
            || ReportsDiscontinuedOperationsSince(firstHalf)
        )
            return null;

        var line = facts
            .Where(f =>
                f.FinancialConceptId == firstHalf.FinancialConceptId
                && f.Unit == firstHalf.Unit
                && f.DimensionsKey == ""
                && f.PeriodType == FactPeriodType.Duration
                && f.PeriodStart == firstHalf.PeriodStart
            )
            .ToList();
        var halves = line.Where(IsConsolidatedHalf).ToList();
        var years = line.Where(f => IsYear(f.PeriodStart, f.PeriodEnd)).ToList();
        if (
            years.Count == 0
            || halves.Any(f => f.PeriodEnd != firstHalf.PeriodEnd)
            || !SameFigure([.. halves, firstHalf])
            || !SameFigure([.. years, year])
            // Two tags of a line can be two measures, a profit with and without minorities.
            || year.FinancialConceptId != firstHalf.FinancialConceptId
                && years.All(f => f.Value != year.Value)
        )
            return null;

        var value = year.Value - firstHalf.Value;
        if (rejectNegative && value < 0m)
            return null;
        return new FinancialFact
        {
            EquityIssuerId = year.EquityIssuerId,
            FinancialConceptId = firstHalf.FinancialConceptId,
            Unit = year.Unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = year.PeriodEnd,
            Value = value,
            FiscalYear = firstHalf.FiscalYear,
            FiscalPeriod = SecFiscalPeriod.H2,
            FiledDate = years.Append(year).Append(firstHalf).Max(f => f.FiledDate),
            Source = firstHalf.Source,
            WorkedOutFrom = [year, firstHalf],
        };
    }

    // Q1 < Q2 < Q3 < Q4 < FullYear. A first half ends where the second quarter does: it leads in a year reported
    // by half-years, and follows the quarter in one that states quarters too.
    private static int ChronologicalRank(SecFiscalPeriod period, bool statesQuarters) =>
        period switch
        {
            SecFiscalPeriod.Q1 => 1,
            SecFiscalPeriod.H1 when statesQuarters => 2,
            SecFiscalPeriod.Q2 => 3,
            SecFiscalPeriod.H1 => 4,
            SecFiscalPeriod.Q3 => 5,
            SecFiscalPeriod.Q4 => 6,
            SecFiscalPeriod.H2 => 7,
            SecFiscalPeriod.FullYear => 8,
            _ => 0,
        };

    // The fiscal year that starts here stands on half-years: it is a fiscal year's start, no 10-Q
    // covers it, and no interim report states this half beside a quarter of a profit.
    private bool IsHalfYearly(DateOnly start) =>
        _yearStarts.Any(year => DaysApart(year, start) <= YearStartToleranceDays)
        && !_income.Any(e =>
            FinancialFactSourcePriority.IsInterimPeriodicForm(e.Form)
            && LiesInYear(e.PeriodStart, e.PeriodEnd, start)
        )
        && !_reports.Values.Any(report =>
            report.StatesQuarter && report.HalfStarts.Contains(start)
        );

    private bool IsReportedFirstHalf(
        DateOnly start,
        IReadOnlyCollection<FinancialFact> halves,
        IReadOnlyCollection<FinancialFact> line
    ) =>
        IsHalfYearly(start)
        && halves.Any(f => ReportsHalf(f.AccessionNumber, f.Form, start))
        && !halves.Any(f =>
            _reports.GetValueOrDefault(f.AccessionNumber ?? "")?.StatesQuarter == true
        )
        && !line.Any(f =>
            LiesInYear(f.PeriodStart, f.PeriodEnd, start)
                && (
                    IsQuarter(f.PeriodStart, f.PeriodEnd)
                    || FinancialFactSourcePriority.IsInterimPeriodicForm(f.Form)
                )
            || DaysApart(f.PeriodStart, start) <= YearStartToleranceDays
                && Span(f.PeriodStart, f.PeriodEnd)
                    is >= FiscalPeriodSpanDays.MinNineMonths
                        and <= FiscalPeriodSpanDays.MaxNineMonths
        );

    // An interim report that states the half as a period of its own. A national half-year report does
    // by its nature. A 6-K must compare the half with the same half of a neighbouring year on an
    // income line: a six-month cash flow line stands beside quarters too.
    private bool ReportsHalf(string accessionNumber, DocumentType form, DateOnly start)
    {
        if (string.IsNullOrEmpty(accessionNumber) || !_forms.Contains(form))
            return false;
        var report = _reports.GetValueOrDefault(accessionNumber);
        if (report?.StatesQuarter == true)
            return false;
        return _forms.IsNational(form)
            || report != null
                && report.HalfStarts.Contains(start)
                && report.HalfStarts.Any(other =>
                    DaysApart(other, start)
                        is >= FiscalPeriodSpanDays.MinAnnual
                            and <= FiscalPeriodSpanDays.MaxAnnual
                );
    }

    private bool StatesQuarterlyProfit(DateOnly start) =>
        _income.Any(e =>
            e.Kind == HalfYearEvidenceKind.Profit
            && e.IsConsolidated
            && IsQuarter(e.PeriodStart, e.PeriodEnd)
            && LiesInYear(e.PeriodStart, e.PeriodEnd, start)
        );

    private bool ReportsDiscontinuedOperationsSince(FinancialFact firstHalf)
    {
        var fromStart = _discontinued.Where(e => e.PeriodStart == firstHalf.PeriodStart).ToList();
        return fromStart.Any(e => IsYear(e.PeriodStart, e.PeriodEnd))
            && !fromStart.Any(e => IsHalf(e.PeriodStart, e.PeriodEnd));
    }

    private static bool SameFigure(IReadOnlyCollection<FinancialFact> versions)
    {
        var lowest = versions.Min(f => f.Value);
        var highest = versions.Max(f => f.Value);
        return highest - lowest
            <= SameFigureTolerance * Math.Max(Math.Abs(lowest), Math.Abs(highest));
    }

    private static bool IsConsolidatedHalf(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Duration
        && fact.DimensionsKey == ""
        && IsHalf(fact.PeriodStart, fact.PeriodEnd);

    private static bool IsQuarter(DateOnly start, DateOnly end) =>
        Span(start, end)
            is >= FiscalPeriodSpanDays.MinQuarter
                and <= FiscalPeriodSpanDays.MaxQuarter;

    private static bool IsHalf(DateOnly start, DateOnly end) =>
        Span(start, end)
            is >= FiscalPeriodSpanDays.MinHalfYear
                and <= FiscalPeriodSpanDays.MaxHalfYear;

    private static bool IsYear(DateOnly start, DateOnly end) =>
        Span(start, end) is >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual;

    private static bool LiesInYear(DateOnly start, DateOnly end, DateOnly yearStart) =>
        start.DayNumber >= yearStart.DayNumber - YearStartToleranceDays
        && end.DayNumber <= yearStart.DayNumber + FiscalPeriodSpanDays.MaxAnnual;

    private static int DaysApart(DateOnly left, DateOnly right) =>
        Math.Abs(left.DayNumber - right.DayNumber);

    private static int Span(DateOnly start, DateOnly end) => end.DayNumber - start.DayNumber;

    private static Dictionary<
        (FactTaxonomy Taxonomy, string Tag),
        HalfYearEvidenceKind
    > CollectEvidenceConcepts()
    {
        var concepts = new Dictionary<(FactTaxonomy Taxonomy, string Tag), HalfYearEvidenceKind>
        {
            [(FactTaxonomy.UsGaap, "IncomeLossFromDiscontinuedOperationsNetOfTax")] =
                HalfYearEvidenceKind.DiscontinuedOperations,
            [
                (
                    FactTaxonomy.UsGaap,
                    "IncomeLossFromDiscontinuedOperationsNetOfTaxAttributableToReportingEntity"
                )
            ] = HalfYearEvidenceKind.DiscontinuedOperations,
            [(FactTaxonomy.IfrsFull, "ProfitLossFromDiscontinuedOperations")] =
                HalfYearEvidenceKind.DiscontinuedOperations,
        };
        Add(IncomeAliases, HalfYearEvidenceKind.Income);
        Add(ProfitAliases, HalfYearEvidenceKind.Profit);
        return concepts;

        void Add(IEnumerable<string> aliases, HalfYearEvidenceKind kind)
        {
            foreach (var alias in aliases)
                if (FinancialConceptAliases.TryResolve(alias, out var references))
                    foreach (var reference in references)
                        concepts[(reference.Taxonomy, reference.Tag)] = kind;
        }
    }
}
