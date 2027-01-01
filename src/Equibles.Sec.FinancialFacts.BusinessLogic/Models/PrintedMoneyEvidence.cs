using Equibles.Core.Extensions;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>Whole-report counts and a bounded sample of the unit headings behind them.</summary>
public sealed record PrintedMoneyEvidence(
    PrintedMoneyTotals Totals,
    int OccurrenceCount,
    int ConflictingOccurrenceCount,
    IReadOnlyList<PrintedMoneyOccurrence> Occurrences
)
{
    public bool Truncated => Occurrences.Count < OccurrenceCount;
}

/// <summary>A repeated heading gets a new position even when the words are identical.</summary>
public sealed record PrintedMoneyOccurrence(
    int Position,
    string PrintedUnit,
    int Scale,
    PrintedMoneyTotals Totals,
    PrintedMoneyExample Example
);

public sealed record PrintedMoneyTotals(
    PrintedMoneyTally Bound,
    PrintedMoneyTally Agreeing,
    IReadOnlyDictionary<int, PrintedMoneyTally> Factors
);

/// <summary>One-based positions among nonzero money figures, including those without a heading.</summary>
public sealed record PrintedMoneyTally(
    int Instants,
    int Periods,
    int? FirstFigure,
    int? LastFigure
);

/// <summary>Only the printed and filed fields needed to inspect a disagreement.</summary>
public sealed record PrintedMoneyExample(
    string Tag,
    string Unit,
    DateOnly Date,
    string Printed,
    string PrintedUnit,
    int? FiledScale,
    decimal Value
)
{
    internal const int MaxLength = 60;

    public static PrintedMoneyExample From(PrintedMoneyFigure figure) =>
        new(
            figure.Fact.Tag.TruncateToFit(MaxLength),
            figure.Fact.Unit.TruncateToFit(MaxLength),
            figure.Fact.PeriodEnd,
            figure.Text.TruncateToFit(MaxLength),
            figure.Unit.Text.TruncateToFit(MaxLength),
            figure.Fact.FiledScale,
            figure.Fact.Value
        );
}
