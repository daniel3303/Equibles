namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>What shows that a bank's year and quarters cover one period although their dates are a day apart.</summary>
public enum BankPeriodMatchKind
{
    /// <summary>Another report states the same year from the first quarter's own first day.</summary>
    AlignedYear = 1,

    /// <summary>Another report states the same quarter from the day after the one before it.</summary>
    AlignedQuarter = 2,

    /// <summary>A report states the nine months from the year's first day, and the quarters add up to them.</summary>
    NineMonths = 3,
}
