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
)
{
    /// <summary>The filing that states the count.</summary>
    public string AccessionNumber { get; init; }

    /// <summary>
    /// Set when the count is not the cover page's own: what the report proves the cover page counts beyond, or
    /// leaves out of, the common stock of outside owners, on the split basis of <see cref="AsOf"/>.
    /// </summary>
    public ShareCountCorrection Correction { get; init; }
}
