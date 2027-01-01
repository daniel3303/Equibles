using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>One exact period of an issuer in one unit, whichever filing states it.</summary>
public readonly record struct RevenuePeriod(
    Guid IssuerId,
    string Unit,
    DateOnly Start,
    DateOnly End
)
{
    public int Days => End.DayNumber - Start.DayNumber;

    /// <summary>
    /// Whether two filings date one fiscal period, whose first or last day they can set a day apart: Zions' 10-Q
    /// starts the second quarter of 2011 on March 31, the next year's on April 1.
    /// </summary>
    internal bool IsSamePeriodAs(RevenuePeriod other) =>
        IssuerId == other.IssuerId
        && Unit == other.Unit
        && Math.Abs(Start.DayNumber - other.Start.DayNumber) <= MaxDriftDays
        && Math.Abs(End.DayNumber - other.End.DayNumber) <= MaxDriftDays;

    internal static RevenuePeriod Of(FinancialFact fact) =>
        new(fact.EquityIssuerId, fact.Unit, fact.PeriodStart, fact.PeriodEnd);

    private const int MaxDriftDays = 1;
}
