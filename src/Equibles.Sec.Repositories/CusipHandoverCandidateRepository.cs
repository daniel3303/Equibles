using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class CusipHandoverCandidateRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<CusipHandoverCandidate>(dbContext) { }
