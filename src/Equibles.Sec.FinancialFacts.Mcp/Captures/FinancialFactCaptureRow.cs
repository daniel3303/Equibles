using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
using Equibles.Sec.FinancialFacts.BusinessLogic.NotedFigures;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Mcp.Captures;

// One printed fact: the value as the table prints it (today's split basis, or as filed where AsFiled), its unit and the
// period it covers. FiscalYear is the company's own year label, as printed; Summed marks a figure summed from parts,
// Derived a quarter or half-year worked out from longer figures (never one that is only calculated), WithImpairment a figure that includes impairment,
// StandInMarker the mark of a figure an anchored stand-in gives (AnchoredStandIn), null for a stated one. Filed is null
// for a figure a host states that no one filing states (IAnnualFinancialFactsReader): no other date stands in for it.
// YearChangeRefusal and FiveYearChangeRefusal say why no change of this row against the same period one and five years
// earlier may be shown (ChangeRefusals), null where it may; only GetFinancialFact's rows carry them. AsFirstFiled marks
// a worked-out fourth quarter that stands on its year's own report where a later one restates the year, so it need not
// add up to the year shown; AsFiled is about splits and says nothing of it.
public sealed record FinancialFactCaptureRow(
    int FiscalYear,
    SecFiscalPeriod Period,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    decimal Value,
    string Unit,
    bool AsFiled,
    bool Summed,
    string Form,
    DateOnly? Filed,
    bool Derived = false,
    bool WithImpairment = false,
    string StandInMarker = null,
    Guid? DocumentId = null,
    ChangeRefusal? YearChangeRefusal = null,
    ChangeRefusal? FiveYearChangeRefusal = null,
    bool AsFirstFiled = false
)
{
    // How the figure was calculated, null for a reported one. Null too for a worked-out quarter or half-year, whose
    // capture's notes say what it comes from. An init member, so the record deconstructs as it did.
    public FactCalculation Calculation { get; init; }

    // The host's note on a figure it holds outside its facts, null for every other row. Such a row is printed with its
    // mark and nothing is computed with it: no change into or out of its period, no ratio, no sum.
    public NotedFigure Noted { get; init; }

    // Which report the value comes from when the earliest available ones were asked for; null in the latest reading and
    // for a calculated figure, which no filing states.
    public SourceReport SourceReport { get; init; }

    // What a bank's yearly revenue is, as its row prints it: before interest expense, after it, after the loan-loss
    // provision as well, or unconfirmed. Null for a year without interest expense, unless its report files a
    // loan-loss provision of zero, and for every other row.
    public string RevenueMeasure { get; init; }
}
