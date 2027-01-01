using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class CusipReorgExchangeEvidenceRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<CusipReorgExchangeEvidence>(dbContext);
