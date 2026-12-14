namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>Why <see cref="BalanceSheetEvaluator"/> refused a balance, or why it only suspects one.</summary>
public enum BalanceSheetRule
{
    /// <summary>A total another filing states a thousand- or million-fold apart for the same date, the filing being identified as the off side.</summary>
    TotalAgainstOtherFilings = 1,

    /// <summary>A total its own filing's line stands far above, its neighbouring sheets showing the total is the figure off scale.</summary>
    TotalBelowOwnLine = 2,

    /// <summary>A line far above its own filing's trusted totals at the same date.</summary>
    LineAboveOwnTotal = 3,

    /// <summary>A line another filing states a thousand- or million-fold apart for the same date, the filing being identified as the off side.</summary>
    LineAgainstOtherFilings = 4,

    /// <summary>A thousand- or million-fold jump the same filing contradicts with an equivalent balance at the previous scale.</summary>
    JumpAgainstEquivalentBalance = 5,

    /// <summary>A thousand- or million-fold drop to a figure off the rounding every other line of its statement column keeps.</summary>
    JumpOffStatementPrecision = 6,

    /// <summary>A thousand- or million-fold jump in a filing other filings show to be off by that same factor.</summary>
    JumpInMisscaledFiling = 7,

    /// <summary>Suspicion only: filings disagree by a scale factor and nothing identifies the off side.</summary>
    UnresolvedDisagreement = 101,

    /// <summary>Suspicion only: a line stands above its total and nothing says which of the two is off.</summary>
    UnresolvedIdentity = 102,

    /// <summary>Suspicion only: a thousand- or million-fold jump with no second contradiction.</summary>
    UnprovenJump = 103,
}
