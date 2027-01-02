using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The bank figures a series leaves out: a fee inside noninterest income that cannot stand for a quarter of a
/// broader annual total, and a sum a later filing contradicts. Each leaves before subtraction and its place stays
/// empty through quarter synthesis.
/// </summary>
public sealed class WithheldBankRevenue
{
    public static readonly WithheldBankRevenue None = new([], []);
    private readonly HashSet<FinancialFact> _lines;
    private readonly List<FinancialFact> _zeros;
    private readonly BankRevenueCandidates _candidates;
    private readonly HashSet<FinancialFact> _rehomed;

    /// <summary>The fiscal years whose own total is before interest expense: no net sum belongs to one.</summary>
    public IReadOnlySet<int> YearsBeforeInterest { get; private init; } = new HashSet<int>();

    private WithheldBankRevenue(
        HashSet<FinancialFact> lines,
        List<FinancialFact> zeros,
        BankRevenueCandidates candidates = null,
        HashSet<FinancialFact> rehomed = null
    )
    {
        _lines = lines;
        _zeros = zeros;
        _candidates = candidates;
        _rehomed = rehomed ?? [];
    }

    /// <summary>Judge an issuer's revenue after the bank fold has supplied its totals.</summary>
    public static WithheldBankRevenue Of(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, int> priority,
        IReadOnlyDictionary<Guid, FinancialConceptAliases.ConceptRef> concepts,
        IReadOnlyCollection<FinancialFact> interest,
        IReadOnlyCollection<FinancialFact> other
    )
    {
        if (interest.Count == 0 || other.Count == 0)
            return None;
        var lines = new BankFeeLines(concepts, interest, other);
        var filed = facts.Where(FiledBankRevenue.IsFiled).ToList();
        if (!filed.Exists(lines.IsLine))
            return None;

        // A year itself shown as a fee, or tied with one, may share its quarters' basis.
        var keep = filed
            .GroupBy(f => (f.EquityIssuerId, f.FiscalYear))
            .Where(year =>
                FinancialFactSeriesShaper.SelectAnnual(year, priority) is var annual
                && (annual.EquallyRanked.Any(lines.IsLine) || annual.IsWithheld)
            )
            .Select(year => year.Key)
            .ToHashSet();
        var withheld = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        foreach (var span in filed.GroupBy(RevenuePeriod.Of))
        {
            if (
                span.Key.Days >= FiscalPeriodSpanDays.MinAnnual
                || !CurrencyUnits.IsCurrency(span.Key.Unit)
                || span.Any(f => lines.IsLine(f) && keep.Contains((f.EquityIssuerId, f.FiscalYear)))
                || AnnualTransitionStubs.IsCorroborated(
                    span.First(),
                    facts.Where(f =>
                        f.EquityIssuerId == span.Key.IssuerId && f.Unit == span.Key.Unit
                    )
                )
            )
                continue;
            foreach (var year in span.GroupBy(f => f.FiscalYear))
            {
                var shown = year.OrderBy(f => FinancialFactSourcePriority.Rank(f.Form))
                    .ThenBy(f => priority.GetValueOrDefault(f.AliasRankConceptId, int.MaxValue))
                    .ThenByDescending(f => f.FiledDate)
                    .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal)
                    .First();
                if (lines.IsLine(shown) && lines.AreInside(filed, shown))
                    withheld.UnionWith(span.Where(lines.IsLine));
            }
        }
        return withheld.Count == 0 ? None : new(withheld, []);
    }

    /// <summary>The same figures and more, with the same refusals for each.</summary>
    public WithheldBankRevenue And(IEnumerable<FinancialFact> more) =>
        new(
            _lines.Concat(more).ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance),
            _zeros,
            _candidates,
            _rehomed
        )
        {
            YearsBeforeInterest = YearsBeforeInterest,
        };

    /// <summary>
    /// The same figures and the filed zeros left out as no revenue (<see cref="BankSumProof.WithholdsFiledZero"/>).
    /// Unlike the others they contradict no figure of another period: they only keep their own place
    /// (<see cref="KeepPlaces"/>).
    /// </summary>
    public WithheldBankRevenue AndFiledZeros(IEnumerable<FinancialFact> zeros) =>
        new(_lines, [.. _zeros, .. zeros], _candidates, _rehomed)
        {
            YearsBeforeInterest = YearsBeforeInterest,
        };

    /// <summary>The same figures, for a reading that keeps these years before interest expense.</summary>
    public WithheldBankRevenue Beside(IReadOnlySet<int> yearsBeforeInterest) =>
        new(_lines, _zeros, _candidates, _rehomed) { YearsBeforeInterest = yearsBeforeInterest };

    /// <summary>
    /// The same figures, with every row a reader works out or restores later judged like the tags it started from
    /// (<see cref="BankRevenueCandidates.Withholds"/>).
    /// </summary>
    public WithheldBankRevenue JudgedBy(BankRevenueCandidates candidates) =>
        new(_lines, _zeros, candidates, _rehomed) { YearsBeforeInterest = YearsBeforeInterest };

    /// <summary>
    /// The same figures, with the totals a later report states for a period that had only a line after the provision, each
    /// under the period's own stamp (<see cref="VacatedBankRevenue"/>).
    /// </summary>
    internal WithheldBankRevenue WithRehomed(IEnumerable<FinancialFact> rehomed) =>
        new(
            _lines,
            _zeros,
            _candidates,
            rehomed.ToHashSet<FinancialFact>(ReferenceEqualityComparer.Instance)
        )
        {
            YearsBeforeInterest = YearsBeforeInterest,
        };

    /// <summary>
    /// Whether the row is such a total. The tags of the period's own reports cannot show it, so a reader of one period
    /// takes it from the series.
    /// </summary>
    public bool IsRehomed(FinancialFact row) => _rehomed.Contains(row);

    /// <summary>The rows without one that cannot be the bank's revenue, or that comes from a figure that cannot.</summary>
    public List<FinancialFact> Standing(List<FinancialFact> rows) =>
        _candidates == null ? rows : rows.FindAll(row => !_candidates.Withholds(row));

    /// <summary>
    /// The rows after a reader replaced some of them, each beside its own: a replacement that cannot stand gives its
    /// place back.
    /// </summary>
    public List<FinancialFact> Standing(
        IReadOnlyList<FinancialFact> rows,
        IReadOnlyList<FinancialFact> replaced
    ) =>
        _candidates == null
            ? [.. replaced]
            : [.. rows.Zip(replaced, (own, other) => _candidates.Withholds(other) ? own : other)];

    public List<FinancialFact> Without(List<FinancialFact> facts) =>
        _lines.Count == 0 ? facts : facts.FindAll(f => !_lines.Contains(f));

    private IEnumerable<FinancialFact> All => _lines.Concat(_zeros);

    /// <summary>
    /// Whether a tag left out beside a refused sum, or as a line after the provision, was the only figure of the sum's
    /// exact dates. A proven sum then has to be shown, also in a year that keeps other tags, unless that year is before
    /// interest expense.
    /// </summary>
    public bool LeavesEmpty(FinancialFact sum, List<FinancialFact> facts) =>
        _candidates != null
        && !YearsBeforeInterest.Contains(sum.FiscalYear)
        && LeavesEmpty(
            sum,
            _lines,
            facts,
            f => _candidates.Proof.RefusesRevenueOf(f) || _candidates.IsAfterProvision(f)
        );

    internal static bool LeavesEmpty(
        FinancialFact sum,
        IEnumerable<FinancialFact> leftOut,
        List<FinancialFact> facts,
        Func<FinancialFact, bool> leavesTheSum
    )
    {
        var period = RevenuePeriod.Of(sum);
        return leftOut.Any(f =>
                f.FinancialConceptId != BankTopLine.ConceptId
                && RevenuePeriod.Of(f) == period
                && leavesTheSum(f)
            ) && !facts.Exists(f => RevenuePeriod.Of(f) == period);
    }

    /// <summary>The withheld fiscal years.</summary>
    public IEnumerable<FinancialFact> Years =>
        All.Where(f =>
            f.FiscalPeriod == SecFiscalPeriod.FullYear
            && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber >= FiscalPeriodSpanDays.MinAnnual
        );

    /// <summary>The withheld quarters under their own labels, a fourth filed under its year among them.</summary>
    /// <param name="facts">What the series reads, whose years name the fourth quarters.</param>
    public List<FinancialFact> Quarters(List<FinancialFact> facts) => QuartersOf(All, facts);

    private static List<FinancialFact> QuartersOf(
        IEnumerable<FinancialFact> lines,
        List<FinancialFact> facts
    ) =>
        lines
            .Where(f =>
                f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber <= FiscalPeriodSpanDays.MaxQuarter
            )
            .GroupBy(f => (f.EquityIssuerId, f.Unit))
            .SelectMany(group =>
                ReportedQuarterPromotion.WithPromotedFourthQuarters([
                    .. facts.Where(f =>
                        (f.EquityIssuerId, f.Unit) == group.Key
                        && f.FiscalPeriod == SecFiscalPeriod.FullYear
                        && f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber
                            >= FiscalPeriodSpanDays.MinAnnual
                    ),
                    .. group,
                ])
            )
            .Where(f => f.FiscalPeriod != SecFiscalPeriod.FullYear)
            .ToList();

    /// <summary>
    /// Whether a shown year is the bank's sum: the sum itself, or the bank's own tag where its report proves the two
    /// equal. Those are the tagged years whose sums the reading keeps beside the tag (<see cref="BankFeeYears"/>); a
    /// year totalled on another basis, such as before interest expense, has none there.
    /// </summary>
    /// <param name="facts">As <see cref="Quarters"/> takes them.</param>
    public static bool ShowsTheSum(FinancialFact year, List<FinancialFact> facts) =>
        year.FinancialConceptId == BankTopLine.ConceptId
        || RevenueFiling.TryOf(year, out var filing)
            && facts.Exists(sum =>
                sum.FinancialConceptId == BankTopLine.ConceptId
                && sum.BankParts != null
                && sum.FiscalYear == year.FiscalYear
                && sum.FiscalPeriod == SecFiscalPeriod.FullYear
                && RevenueFiling.TryOf(sum, out var stating)
                && stating == filing
            );

    /// <summary>The positive sums a filing states for a quarter and a later filing contradicts.</summary>
    internal IEnumerable<FinancialFact> ContradictedQuarters(List<FinancialFact> facts) =>
        Quarters(facts).Where(quarter => quarter.BankParts != null && quarter.Value > 0m);

    /// <summary>
    /// Whether a filing states both parts of a sum for this quarter of the year, though a later one contradicts it.
    /// The marker of a refused period is no such quarter: it has no parts, since no filing states that sum. A quarter
    /// filed only inside a contradicted half-year or nine-month sum is not found.
    /// </summary>
    /// <param name="year">The full-year sum, whose dates and unit the quarter has to share, not only its stamp.</param>
    /// <param name="facts">As <see cref="Quarters"/> takes them.</param>
    public bool HasContradictedQuarter(
        FinancialFact year,
        SecFiscalPeriod period,
        List<FinancialFact> facts
    ) => ContradictedQuarters(facts).Any(quarter => IsQuarterOf(quarter, year, period));

    /// <summary>
    /// Whether a figure is this quarter of the year by its dates, unit and length too. A report can stamp the prior
    /// year's quarter with its own year, so the stamp alone does not say so.
    /// </summary>
    public static bool IsQuarterOf(
        FinancialFact quarter,
        FinancialFact year,
        SecFiscalPeriod period
    ) =>
        quarter.FiscalYear == year.FiscalYear
        && quarter.FiscalPeriod == period
        && quarter.Unit == year.Unit
        && quarter.PeriodStart >= year.PeriodStart
        && quarter.PeriodEnd < year.PeriodEnd
        && quarter.PeriodEnd.DayNumber - quarter.PeriodStart.DayNumber
            >= FiscalPeriodSpanDays.MinQuarter;

    /// <summary>
    /// A derived quarter cannot fill a withheld span, nor an older comparative take its label. Rows to show also pass
    /// <see cref="KeepPlaces"/>, which guards the label of every figure left out.
    /// </summary>
    public List<FinancialFact> Filter(List<FinancialFact> rows, List<FinancialFact> facts)
    {
        rows = Standing(rows);
        if (_lines.Count == 0)
            return rows;
        var quarters = QuartersOf(_lines, facts);
        return rows.FindAll(row =>
        {
            return !quarters.Any(q =>
                q.EquityIssuerId == row.EquityIssuerId
                && q.Unit == row.Unit
                && (RebuildsTheSpan(q) || TakesTheLabel(q))
            );

            bool RebuildsTheSpan(FinancialFact q) =>
                q.PeriodEnd == row.PeriodEnd
                && StatementQuarterDerivation.IsDerived(row)
                // A quarter whose tag or sum cannot stand can have a proof of its own.
                && _candidates?.ProvesRemainder(row) != true
                // A line after the provision says nothing against figures worked out from standard totals.
                && !(_candidates?.IsAfterProvision(q) == true && _candidates.IsStandard(row));

            bool TakesTheLabel(FinancialFact q) =>
                q.FiscalYear == row.FiscalYear
                && q.FiscalPeriod == row.FiscalPeriod
                && q.PeriodStart > row.PeriodEnd;
        });
    }

    /// <summary>
    /// The picked rows without one that takes the place of a figure left out: an older comparative under its label, or,
    /// for a filed zero, its quarter worked out from longer figures. Leaving a figure out supports neither. For rows to
    /// show or subtract, never for the versions a proof reads.
    /// </summary>
    /// <param name="facts">As <see cref="Quarters"/> takes them.</param>
    public List<FinancialFact> KeepPlaces(List<FinancialFact> rows, List<FinancialFact> facts)
    {
        if (_lines.Count == 0 && _zeros.Count == 0)
            return rows;
        List<FinancialFact> places = [.. All, .. Quarters(facts)];
        List<FinancialFact> zeros = [.. _zeros, .. QuartersOf(_zeros, facts)];
        return rows.FindAll(row =>
            !BankFiledZeros.IsBehind(row, places)
            && (
                row.FinancialConceptId == BankTopLine.ConceptId
                || !StatementQuarterDerivation.IsDerived(row)
                || !zeros.Exists(zero =>
                    zero.PeriodEnd == row.PeriodEnd && BankFiledZeros.HasLabelOf(zero, row)
                )
            )
        );
    }
}
