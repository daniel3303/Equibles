using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class CusipHandoverVerdictRepository : BaseRepository<CusipHandoverVerdict>
{
    public CusipHandoverVerdictRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<CusipHandoverVerdict> GetByIssuer(Guid issuerId) =>
        GetAll().Where(verdict => verdict.EquityIssuerId == issuerId);

    /// <summary>A converted number needs a surviving documentary verdict for its own issuer.</summary>
    public IQueryable<CusipHandoverVerdict> GetDocumentedHandovers() =>
        GetAll()
            .Where(row =>
                row.Verdict == CusipHandoverOutcome.Proven
                && row.WithdrawalProof == null
                && row.ProofKind != null
                && row.ProofKind != CusipHandoverProof.SameNumber
            );
}
