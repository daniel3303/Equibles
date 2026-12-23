using Equibles.Data;
using Equibles.GovernmentContracts.Data.Models;

namespace Equibles.GovernmentContracts.Repositories;

public class GovernmentSubcontractOwnerListRepository
    : BaseRepository<GovernmentSubcontractOwnerList>
{
    public GovernmentSubcontractOwnerListRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }
}
