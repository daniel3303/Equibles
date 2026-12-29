using Equibles.Core.Extensions;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Compares the unit a European report prints over its tables with the scale its tags carry. The digits on the page times
/// the printed unit have to be the tagged value. One report prints 4,529 under "DKK million" and tags it with a scale of
/// 3, so it reads 4.5 million for 4.5 billion, and no second report is needed to see it.
/// </summary>
/// <remarks>
/// It judges a report as a whole and only records what it finds: no figure is corrected or withheld on it. A heading can
/// be the misprint and a unit can be read over the wrong table, so whatever is not nearly unanimous is silent.
/// </remarks>
public static class PrintedMoneyScale
{
    /// <summary>
    /// Recorded with each verdict; raise it when a verdict can change on the same report, the unit words and the limits
    /// of <see cref="Parsers.PrintedMoneyUnitReader"/> included. Every report is then judged again.
    /// </summary>
    public const int Version = 1;

    // Twenty-two European annual and interim reports and 120 SEC filings show where these can stand. The European ones hold
    // 105 to 516 money figures each. Fifteen have nearly all of them bound, seven under half; within a report all bound ones
    // say the same. Every SEC filing is tagged at its printed scale; those where most bound figures seem to disagree have
    // under a quarter of them bound, and where at least four fifths are bound a wrong factor never reaches an eighth.
    private const int MinFigures = 20;
    private const decimal MinBoundShare = 0.9m;
    private const decimal MinSameShare = 0.95m;

    // One heading printed "millions" over whole dollars in an otherwise right report; the next one did not.
    private const int MinStatements = 2;

    private const int MaxExamples = 3;
    private const int MaxOccurrences = 12;
    private static readonly int[] SupportedFactors = [-9, -6, -3, 3, 6, 9];

    public static PrintedMoneyScaleReading Judge(IReadOnlyCollection<PrintedMoneyFigure> figures)
    {
        // A zero is the same at every scale.
        var shown = figures.Where(figure => figure.Fact.Value != 0).ToList();
        var bound = shown.Where(figure => figure.Unit != null).ToList();
        var agreeing = bound.Count(figure => Off(figure) == 0);
        // GroupBy keeps the first appearance of each factor. MaxBy keeps the first group on a tie.
        var contradicting =
            bound
                .Where(figure => SupportedFactors.Contains(Off(figure)))
                .GroupBy(Off)
                .MaxBy(factor => factor.Count())
                ?.ToList()
            ?? [];
        var statements = contradicting.DistinctBy(figure => figure.Unit.Position).ToList();
        var reading = new PrintedMoneyScaleReading
        {
            Figures = shown.Count,
            Bound = bound.Count,
            Agreeing = agreeing,
            Contradicting = contradicting.Count,
            ContradictingStatements = statements.Count,
            ContradictingInstants = contradicting.Count(figure => figure.Fact.IsInstant),
            Evidence = contradicting.Count == 0 ? null : Evidence(shown),
        };
        if (shown.Count < MinFigures)
            return reading with
            {
                Verdict = PrintedMoneyScaleVerdict.Silent,
                Reason = PrintedMoneyScaleReason.FewFigures,
            };
        if (bound.Count < MinBoundShare * shown.Count)
            return reading with
            {
                Verdict = PrintedMoneyScaleVerdict.Silent,
                Reason = PrintedMoneyScaleReason.FewBound,
            };
        if (agreeing >= MinSameShare * bound.Count)
            return reading with { Verdict = PrintedMoneyScaleVerdict.Agrees };
        if (contradicting.Count < MinSameShare * bound.Count)
            return reading with { Verdict = PrintedMoneyScaleVerdict.Mixed };
        if (statements.Count < MinStatements)
            return reading with
            {
                Verdict = PrintedMoneyScaleVerdict.Silent,
                Reason = PrintedMoneyScaleReason.OneStatement,
            };
        return reading with
        {
            Verdict = PrintedMoneyScaleVerdict.Contradicted,
            Factor = Off(contradicting[0]),
            Examples = statements.Take(MaxExamples).ToList(),
        };
    }

    private readonly record struct LocatedFigure(
        PrintedMoneyFigure Figure,
        int Position,
        int Factor
    )
    {
        public int Heading => Figure.Unit.Position;
    }

    private static PrintedMoneyEvidence Evidence(List<PrintedMoneyFigure> shown)
    {
        var bound = shown
            .Select((figure, index) => (Figure: figure, Position: index + 1))
            .Where(item => item.Figure.Unit != null)
            .Select(item => new LocatedFigure(item.Figure, item.Position, Off(item.Figure)))
            .ToList();
        var headings = bound.GroupBy(item => item.Heading).ToList();
        var conflicts = bound.Where(item => SupportedFactors.Contains(item.Factor)).ToList();

        // Repeated headings can exhaust the sample before a different scale or a correctly tagged table appears.
        var retained = conflicts
            .DistinctBy(item => item.Factor)
            .Select(item => item.Heading)
            .ToHashSet();
        var agreement = headings.FirstOrDefault(group => group.All(item => item.Factor == 0));
        if (agreement != null)
            retained.Add(agreement.Key);
        foreach (var heading in headings)
        {
            if (retained.Count >= MaxOccurrences)
                break;
            retained.Add(heading.Key);
        }

        return new PrintedMoneyEvidence(
            Totals(bound, includeEmpty: true),
            headings.Count,
            conflicts.DistinctBy(item => item.Heading).Count(),
            headings.Where(group => retained.Contains(group.Key)).Select(Occurrence).ToList()
        );
    }

    private static PrintedMoneyOccurrence Occurrence(IGrouping<int, LocatedFigure> heading)
    {
        var unit = heading.First().Figure.Unit;
        var example = heading.FirstOrDefault(item => SupportedFactors.Contains(item.Factor)).Figure;
        return new PrintedMoneyOccurrence(
            unit.Position,
            unit.Text.TruncateToFit(PrintedMoneyExample.MaxLength),
            unit.Scale,
            Totals(heading, includeEmpty: false),
            example == null ? null : PrintedMoneyExample.From(example)
        );
    }

    private static PrintedMoneyTotals Totals(IEnumerable<LocatedFigure> figures, bool includeEmpty)
    {
        var byFactor = figures.ToLookup(item => item.Factor);
        return new PrintedMoneyTotals(
            Count(figures),
            Count(byFactor[0]),
            SupportedFactors
                .Where(factor => includeEmpty || byFactor.Contains(factor))
                .ToDictionary(factor => factor, factor => Count(byFactor[factor]))
        );
    }

    private static PrintedMoneyTally Count(IEnumerable<LocatedFigure> figures)
    {
        int? first = null;
        int? last = null;
        var instants = 0;
        var periods = 0;
        foreach (var item in figures)
        {
            first ??= item.Position;
            last = item.Position;
            if (item.Figure.Fact.IsInstant)
                instants++;
            else
                periods++;
        }
        return new PrintedMoneyTally(instants, periods, first, last);
    }

    // The tagged value is the printed digits times ten to the filed scale, so the two units compare without the digits.
    private static int Off(PrintedMoneyFigure figure) =>
        figure.Unit.Scale - (figure.Fact.FiledScale ?? 0);
}
