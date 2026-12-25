using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class RegistrantFilingListReadRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<RegistrantFilingListRead>(dbContext);
