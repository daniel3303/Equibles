using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Whether a claimed number belongs to another security. <see cref="NeedsFirstReport"/> asks for the
/// issuer's first report on EDGAR, the only fact left that could show it.
/// </summary>
public sealed record CusipWithdrawalDecision(
    CusipWithdrawalProof? Proof,
    bool NeedsFirstReport = false
);
