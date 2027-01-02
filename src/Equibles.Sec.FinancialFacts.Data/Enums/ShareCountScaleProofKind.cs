namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>The independent ways to prove the scale of a share count. Two findings of one kind are one proof.</summary>
public enum ShareCountScaleProofKind
{
    /// <summary>Another filing states the count of the same basis and period.</summary>
    Comparative = 1,

    /// <summary>Earnings over earnings per share of the same basis and period.</summary>
    EarningsPerShare = 2,

    /// <summary>The same programme's counts of the periods that make this one up.</summary>
    CumulativeComponents = 3,

    /// <summary>
    /// Another filing's cover page count of a day near the period. It is no average, so it proves a scale only beside the
    /// earnings per share of the count's own filing.
    /// </summary>
    CoverCount = 4,
}
