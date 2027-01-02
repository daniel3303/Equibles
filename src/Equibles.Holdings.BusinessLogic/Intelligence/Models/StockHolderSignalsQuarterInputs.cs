using Equibles.Holdings.Data.Models;

namespace Equibles.Holdings.BusinessLogic.Intelligence.Models;

/// <summary>The quarter-wide inputs the stock signals read besides the filers' books.</summary>
public sealed record StockHolderSignalsQuarterInputs
{
    /// <summary>
    /// Each issuer's cover-page count on the quarter's basis, with its date and basis; an issuer
    /// with none is absent.
    /// </summary>
    public IReadOnlyDictionary<
        Guid,
        (long Shares, DateOnly AsOf, SharesOutstandingBasis Basis)
    > SharesOutstanding { get; init; } =
        new Dictionary<Guid, (long, DateOnly, SharesOutstandingBasis)>();

    /// <summary>Insiders' shares per issuer, only where a consolidated count can divide them.</summary>
    public IReadOnlyDictionary<Guid, long> InsiderShares { get; init; } =
        new Dictionary<Guid, long>();

    /// <summary>
    /// Issuers whose insider total is withheld because one holding may still be counted twice; none
    /// of them is in <see cref="InsiderShares"/>.
    /// </summary>
    public IReadOnlySet<Guid> UnresolvedInsiders { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// Insider balances whose filing lists its trades in another order than their days and closes
    /// elsewhere in it, with no proof for either. Logged, never shown.
    /// </summary>
    public int UndecidedInsiderOrders { get; init; }

    /// <summary>
    /// Insider balances that another named vehicle of their filing starts from, kept in the count with
    /// the shares in doubt. For our own log, never shown.
    /// </summary>
    public int ContestedInsiderBalances { get; init; }

    public IReadOnlyDictionary<
        HolderSecurityKey,
        Schedule13DGCounts
    > BeneficialOwnership { get; init; } = new Dictionary<HolderSecurityKey, Schedule13DGCounts>();

    /// <summary>True when top-scored managers' net buying is measured for this quarter.</summary>
    public bool MeasuresTopScored { get; init; }
}
