namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>One line of a bank's sum as one filing states it, for <see cref="FilingVintage"/>.</summary>
internal sealed record BankLineVersion(
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    decimal Value,
    DateOnly FiledDate,
    int SourceRank,
    string AccessionNumber
) : IFiledPeriod;
