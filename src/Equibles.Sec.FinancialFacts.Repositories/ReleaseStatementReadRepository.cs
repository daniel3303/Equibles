using Equibles.Data;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Repositories;

public class ReleaseStatementReadRepository : BaseRepository<ReleaseStatementRead>
{
    public ReleaseStatementReadRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<ReleaseStatementRead> GetByDocumentId(Guid documentId) =>
        GetAll().Where(read => read.DocumentId == documentId);

    /// <summary>Releases whose statement figures need no other reading.</summary>
    public IQueryable<ReleaseStatementRead> GetCurrent() =>
        GetAll().Where(read => read.MatcherVersion >= ReleaseStatementRead.StandingMatcherVersion);

    /// <summary>Releases whose stated fourth quarter was read under the current rule.</summary>
    public IQueryable<ReleaseStatementRead> GetStatedQuarterCurrent() =>
        GetAll()
            .Where(read =>
                read.StatedQuarterVersion >= ReleaseStatementRead.CurrentStatedQuarterVersion
            );
}
