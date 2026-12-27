using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class CusipOneForOneShadowRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<CusipOneForOneShadow>(dbContext)
{
    /// <summary>
    /// The pairs that only a filing can still admit: every other test passes, and no filing read so far
    /// states a completed exchange of one share for one.
    /// </summary>
    public IQueryable<CusipOneForOneShadow> GetEvidenceWanted() =>
        GetAll()
            .Where(row =>
                row.Candidate.ClosedOn == null
                && row.Predecessor == OneForOneTestResult.Passed
                && row.MarketExit == OneForOneTestResult.Passed
                && row.OwnNumbers == OneForOneTestResult.Passed
                && row.Solvency == OneForOneTestResult.Passed
                && row.Holders == OneForOneTestResult.Passed
                && row.LatePositions == OneForOneTestResult.Passed
                && !DbContext
                    .Set<CusipReorgExchangeEvidence>()
                    .Any(evidence =>
                        evidence.EquityIssuerId == row.Candidate.EquityIssuerId
                        && evidence.Cusip == row.Candidate.Cusip
                        && evidence.Status == ReorgExchangeStatus.VerifiedOneForOne
                    )
            );

    /// <summary>Whether saving would write the tracked row.</summary>
    public bool HasChanges(CusipOneForOneShadow row) =>
        DbContext.Entry(row).State != EntityState.Unchanged;
}
