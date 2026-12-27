using Equibles.Data;
using Equibles.Holdings.Data.Models;

namespace Equibles.Holdings.Repositories;

public class CusipArchiveReadRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<CusipArchiveRead>(dbContext) { }
