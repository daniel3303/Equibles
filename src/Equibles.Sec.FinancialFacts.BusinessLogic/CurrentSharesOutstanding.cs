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
    /// Set when the count is not the one its report states: what the report proves its cover page, or the balance sheet
    /// that stands in for it, to count beyond, or leave out of, the common stock of outside owners, on the split basis
    /// of <see cref="AsOf"/>.
    /// </summary>
    public ShareCountCorrection Correction { get; init; }

    /// <summary>
    /// Set when no count is known: the cover page, or the balance sheet that stands in for it, very probably still
    /// counts the wrong shares, and the report does not prove the right count. <see cref="Shares"/> is 0 then. A
    /// reader shows no count and falls back on no other source, which would state the same cover page; a writer
    /// clears the stored count and the market cap made with it. Its figures are on the split basis of
    /// <see cref="AsOf"/>.
    /// </summary>
    public UnprovenShareCount Unproven { get; init; }
}
