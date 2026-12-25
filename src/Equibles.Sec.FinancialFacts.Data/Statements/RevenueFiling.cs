using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>One filing's consolidated figures for one exact period and unit.</summary>
public readonly record struct RevenueFiling(
    Guid IssuerId,
    string AccessionNumber,
    string Unit,
    DateOnly Start,
    DateOnly End
)
{
    /// <summary>False for a fact no filing states consolidated over a period a reader shows.</summary>
    public static bool TryOf(FinancialFact fact, out RevenueFiling filing)
    {
        filing = new(
            fact.EquityIssuerId,
            fact.AccessionNumber,
            fact.Unit,
            fact.PeriodStart,
            fact.PeriodEnd
        );
        return fact.PeriodType == FactPeriodType.Duration
            && fact.DimensionsKey == ""
            && !string.IsNullOrEmpty(fact.AccessionNumber)
            && filing.Days is > 0 and <= FiscalPeriodSpanDays.MaxAnnual;
    }

    public RevenuePeriod Period => new(IssuerId, Unit, Start, End);

    public int Days => Period.Days;
}
