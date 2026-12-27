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
    /// states a completed exchange of the named registrant's shares, one for one.
    /// </summary>
    /// <param name="readerFloor">Readings of an older reader count as unread.</param>
    public IQueryable<CusipOneForOneShadow> GetEvidenceWanted(int readerFloor) =>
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
                        && evidence.PredecessorCik.TrimStart('0') == row.PredecessorCik
                        && evidence.ReaderVersion >= readerFloor
                        && evidence.Status == ReorgExchangeStatus.VerifiedOneForOne
                    )
            );

    /// <summary>Whether saving would write the tracked row.</summary>
    public bool HasChanges(CusipOneForOneShadow row) =>
        DbContext.Entry(row).State != EntityState.Unchanged;
}
