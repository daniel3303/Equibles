using Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;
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
}
