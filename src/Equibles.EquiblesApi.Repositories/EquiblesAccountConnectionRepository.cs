using Equibles.Data;
using Equibles.EquiblesApi.Data.Models;

namespace Equibles.EquiblesApi.Repositories;

public class EquiblesAccountConnectionRepository : BaseRepository<EquiblesAccountConnection>
{
    public EquiblesAccountConnectionRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }
}
