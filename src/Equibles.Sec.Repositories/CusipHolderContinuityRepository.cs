using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class CusipHolderContinuityRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<CusipHolderContinuity>(dbContext);
