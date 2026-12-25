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
}
