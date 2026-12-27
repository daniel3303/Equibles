using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class CusipSubjectReadRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<CusipSubjectRead>(dbContext) { }
