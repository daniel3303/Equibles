namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>The filing source that produced a resolved current share count.</summary>
public enum SharesOutstandingSourceKind
{
    PeriodicCover = 1,
    PostClosingBeneficialOwnership = 2,
    BalanceSheetFallback = 3,
}

/// <summary>
/// A split-adjusted current share count together with its effective-dated provenance.
/// </summary>
public sealed record CurrentSharesOutstanding(
    long Shares,
    DateOnly AsOf,
    DateOnly Filed,
    SharesOutstandingSourceKind Source,
    long? SupersededPeriodicShares = null
);
