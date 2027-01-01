namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>What the other lines of a bank's own filing prove a tagged revenue figure to be.</summary>
public enum BankRevenueReading
{
    /// <summary>Nothing, or more than one thing.</summary>
    Unresolved = 0,

    /// <summary>One line of the top line, or less than every total its lines allow.</summary>
    Part = 1,

    /// <summary>Net interest income plus noninterest income.</summary>
    Net = 2,

    /// <summary>Interest income plus noninterest income.</summary>
    BeforeInterest = 3,

    /// <summary>
    /// Net interest income after the provision plus noninterest income: a total of its own, neither a part nor the
    /// bank's revenue.
    /// </summary>
    AfterProvision = 4,
}
