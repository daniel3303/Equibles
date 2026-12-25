using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

/// <summary>
/// The listed-CUSIP claims a stored verdict gives to another security: the mirror of
/// <see cref="ReusedSymbolClaims"/>, for a later or an unrelated user of a company's former symbol.
/// </summary>
public static class WithdrawnCusips
{
    private static readonly CusipWithdrawalProof?[] Proofs =
    [
        CusipWithdrawalProof.LaterUser,
        CusipWithdrawalProof.OwnershipNamesOther,
        CusipWithdrawalProof.BeforeFirstReport,
    ];

    /// <summary>
    /// The verdicts that prove a number is not its issuer's. They outlive the claim, which is what keeps
    /// the archive sweeps from recording the pair again.
    /// </summary>
    public static IQueryable<CusipHandoverVerdict> Proven(DbContext dbContext) =>
        dbContext
            .Set<CusipHandoverVerdict>()
            .Where(verdict => Proofs.Contains(verdict.WithdrawalProof));

    /// <summary>Every stored claim such a verdict or one in doubt names, narrowed to one when given.</summary>
    public static IQueryable<WithdrawnCusipClaim> Query(DbContext dbContext, Guid? evidenceId) =>
        from claim in dbContext.Set<EquityListingCusipEvidence>()
        join verdict in dbContext.Set<CusipHandoverVerdict>()
            on new
            {
                claim.EquityIssuerId,
                claim.ListedTicker,
                Cusip = claim.Cusip.ToUpper(),
            } equals new
            {
                verdict.EquityIssuerId,
                verdict.ListedTicker,
                verdict.Cusip,
            }
        where
            verdict.WithdrawalProof != null && (evidenceId == null || claim.Id == evidenceId.Value)
        orderby claim.EquityIssuerId, claim.ListedTicker, verdict.Cusip
        select new WithdrawnCusipClaim
        {
            EvidenceId = claim.Id,
            EquityIssuerId = claim.EquityIssuerId,
            IssuerName = claim.Issuer.Name,
            ListedTicker = claim.ListedTicker,
            Cusip = verdict.Cusip,
            Proof = verdict.WithdrawalProof.Value,
            FirstSettledOn = verdict.FirstSettledOn,
        };
}
