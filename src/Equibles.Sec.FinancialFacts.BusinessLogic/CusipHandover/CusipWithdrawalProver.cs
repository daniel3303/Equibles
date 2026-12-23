using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.CusipHandover;

/// <summary>
/// Judges a stored withdrawal again on what the database says now, for a writer that holds the
/// identity locks. What only EDGAR says is read before them.
/// </summary>
[Service]
public class CusipWithdrawalProver(
    CusipHandoverEvidenceLoader loader,
    CusipHandoverVerdictRepository verdicts,
    EquityIssuerRepository issuers,
    CusipHandoverFilingLists filingLists
)
{
    /// <summary>
    /// Reads the issuer's first report from EDGAR. Called before the locks are taken; a failed read
    /// throws.
    /// </summary>
    public async Task<FirstReportRead> ReadFirstReport(
        Guid issuerId,
        CancellationToken cancellationToken
    )
    {
        var issuer = await issuers
            .GetIssuerRows()
            .AsNoTracking()
            .Where(row => row.Id == issuerId)
            .Select(row => new { row.Cik, row.SecondaryCiks })
            .SingleAsync(cancellationToken);
        return await filingLists.ReadFirstReport(
            CusipHandoverIssuer.CiksOf(issuer.Cik, issuer.SecondaryCiks)
        );
    }

    /// <summary>
    /// The proof that still holds for the claim, or null. The first report counts only when it was read
    /// for the CIKs the issuer has now; null when none was read.
    /// </summary>
    public async Task<CusipWithdrawalProof?> Prove(
        Guid issuerId,
        string listedTicker,
        string cusip,
        FirstReportRead firstReport,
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
            // A clearance read for fewer CIKs only makes the number look more its issuer's.
            BankruptcyReads = CusipHandoverStoredReads.Bankruptcies(stored),
            FirstReportOn =
                firstReport != null && directory.Issuers[issuerId].IsWholeFor(firstReport.Ciks)
                    ? firstReport.On
                    : null,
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
