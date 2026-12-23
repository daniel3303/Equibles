using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>
/// Judges a stored withdrawal again on what the database says now, for a writer that holds the
/// identity locks. It reads nothing from EDGAR.
/// </summary>
[Service]
public class CusipWithdrawalProver(
    CusipHandoverEvidenceLoader loader,
    CusipHandoverVerdictRepository verdicts
)
{
    /// <summary>The proof that still holds for the claim, or null.</summary>
    public async Task<CusipWithdrawalProof?> Prove(
        Guid issuerId,
        string listedTicker,
        string cusip,
        CancellationToken cancellationToken
    )
    {
        var stored = await verdicts
            .GetByIssuer(issuerId)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var verdict = stored.SingleOrDefault(row =>
            row.ListedTicker == listedTicker && row.Cusip == cusip
        );
        var directory = await loader.LoadDirectory(cancellationToken);
        if (
            verdict == null
            || !directory
                .Cases[issuerId]
                .Any(row => row.IsClaim && row.ListedTicker == listedTicker && row.Cusip == cusip)
        )
            return null;
        var evidence = (await loader.LoadEvidence(directory, [issuerId], cancellationToken))[
            issuerId
        ] with
        {
            BankruptcyReads = CusipHandoverStoredReads.Bankruptcies(stored),
            FirstReportOn = CusipHandoverStoredReads.FirstReportNoEarlierThan(verdict),
        };
        return CusipWithdrawalRule
            .Judge(
                evidence,
                listedTicker,
                cusip,
                CusipHandoverRule.Judge(evidence, listedTicker, cusip)
            )
            .Proof;
    }
}
