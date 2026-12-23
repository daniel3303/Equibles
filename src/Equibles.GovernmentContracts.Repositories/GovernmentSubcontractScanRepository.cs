using Equibles.Data;
using Equibles.GovernmentContracts.Data.Models;

namespace Equibles.GovernmentContracts.Repositories;

public class GovernmentSubcontractScanRepository : BaseRepository<GovernmentSubcontractScan>
{
    public GovernmentSubcontractScanRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }
}
