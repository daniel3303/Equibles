using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class CusipOneForOneShadowRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<CusipOneForOneShadow>(dbContext)
{
    /// <summary>
    /// The WorkerCycle row that says when the shadow was last judged whole. The verdict pass before it
    /// has a stamp of its own, which moves on when the shadow fails.
    /// </summary>
    public const string RefreshCycle = "Sec.CusipOneForOneShadow";

    /// <summary>
    /// The pairs that only a filing can still admit: every other test passes, and no filing read so far
    /// states a completed exchange of the named registrant's shares, one for one, for the class and the
    /// last day the number has now. A pair whose class is not known is left out: no reading could count.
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
                && row.OldClassKey != null
                && !DbContext
                    .Set<CusipReorgExchangeEvidence>()
                    .Any(evidence =>
                        evidence.EquityIssuerId == row.Candidate.EquityIssuerId
                        && evidence.Cusip == row.Candidate.Cusip
                        && evidence.PredecessorCik.TrimStart('0') == row.PredecessorCik
                        && evidence.OldClassKey == row.OldClassKey
                        && evidence.LastSettledOn == row.LastSettledOn
                        && evidence.ReaderVersion >= readerFloor
                        && evidence.Status == ReorgExchangeStatus.VerifiedOneForOne
                    )
            );

    /// <summary>Whether saving would write the tracked row.</summary>
    public bool HasChanges(CusipOneForOneShadow row) =>
        DbContext.Entry(row).State != EntityState.Unchanged;
}
