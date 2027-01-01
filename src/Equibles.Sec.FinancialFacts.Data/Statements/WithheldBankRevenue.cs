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

    private WithheldBankRevenue(HashSet<FinancialFact> lines, List<FinancialFact> zeros)
    {
        _lines = lines;
        _zeros = zeros;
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
            _zeros
        );

    /// <summary>
    /// The same figures and the filed zeros left out as no revenue (<see cref="BankSumProof.WithholdsFiledZero"/>).
    /// Unlike the others they contradict no figure of another period: they only keep their own place
    /// (<see cref="KeepPlaces"/>).
    /// </summary>
    public WithheldBankRevenue AndFiledZeros(IEnumerable<FinancialFact> zeros) =>
        new(_lines, [.. _zeros, .. zeros]);

    public List<FinancialFact> Without(List<FinancialFact> facts) =>
        _lines.Count == 0 ? facts : facts.FindAll(f => !_lines.Contains(f));

    private IEnumerable<FinancialFact> All => _lines.Concat(_zeros);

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

    /// <summary>A derived quarter cannot fill a withheld span, nor an older comparative take its label.</summary>
    public List<FinancialFact> Filter(List<FinancialFact> rows, List<FinancialFact> facts)
    {
        if (_lines.Count == 0)
            return rows;
        var quarters = QuartersOf(_lines, facts);
        return rows.FindAll(row =>
            !quarters.Any(q =>
                q.EquityIssuerId == row.EquityIssuerId
                && q.Unit == row.Unit
                && (
                    (q.PeriodEnd == row.PeriodEnd && StatementQuarterDerivation.IsDerived(row))
                    || (
                        q.FiscalYear == row.FiscalYear
                        && q.FiscalPeriod == row.FiscalPeriod
                        && q.PeriodStart > row.PeriodEnd
                    )
                )
            )
        );
    }

    /// <summary>
    /// The picked rows without one that takes the place of a filed zero that states no revenue: an older comparative
    /// under its label, or its quarter worked out from longer figures. Leaving the zero out supports neither. For rows to
    /// show or subtract, never for the versions a proof reads.
    /// </summary>
    /// <param name="facts">As <see cref="Quarters"/> takes them.</param>
    public List<FinancialFact> KeepPlaces(List<FinancialFact> rows, List<FinancialFact> facts)
    {
        if (_zeros.Count == 0)
            return rows;
        List<FinancialFact> places = [.. _zeros, .. QuartersOf(_zeros, facts)];
        return rows.FindAll(row =>
            row.FinancialConceptId == BankTopLine.ConceptId
            || !BankFiledZeros.IsBehind(row, places)
                && !(
                    StatementQuarterDerivation.IsDerived(row)
                    && places.Exists(zero =>
                        zero.PeriodEnd == row.PeriodEnd && BankFiledZeros.HasLabelOf(zero, row)
                    )
                )
        );
    }
}
