namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>Which measure a canonical annual bank revenue figure represents.</summary>
public enum BankRevenueBasis
{
    /// <summary>Net interest income plus noninterest income.</summary>
    Net = 1,

    /// <summary>Revenue including interest expense.</summary>
    BeforeInterest = 2,

    /// <summary>
    /// Net interest income after the loan-loss provision plus noninterest income. Only
    /// <see cref="Statements.BankAnnualMeasures"/> tells it.
    /// </summary>
    AfterProvision = 3,
}
