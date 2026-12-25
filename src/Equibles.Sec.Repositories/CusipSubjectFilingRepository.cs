using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class CusipSubjectFilingRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<CusipSubjectFiling>(dbContext) { }
