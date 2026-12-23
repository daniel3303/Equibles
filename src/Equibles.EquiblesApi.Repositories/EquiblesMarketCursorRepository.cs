using Equibles.Data;
using Equibles.EquiblesApi.Data.Models;

namespace Equibles.EquiblesApi.Repositories;

public class EquiblesMarketCursorRepository : BaseRepository<EquiblesMarketCursor>
{
    public EquiblesMarketCursorRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }
}
