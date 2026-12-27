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

    public static PrintedMoneyScaleReading Judge(IReadOnlyCollection<PrintedMoneyFigure> figures)
    {
        // A zero is the same at every scale.
        var shown = figures.Where(figure => figure.Fact.Value != 0).ToList();
        var bound = shown.Where(figure => figure.Unit != null).ToList();
        var agreeing = bound.Count(figure => Off(figure) == 0);
        var contradicting =
            bound
                .Where(figure => Math.Abs(Off(figure)) is 3 or 6 or 9)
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

    // The tagged value is the printed digits times ten to the filed scale, so the two units compare without the digits.
    private static int Off(PrintedMoneyFigure figure) =>
        figure.Unit.Scale - (figure.Fact.FiledScale ?? 0);
}
