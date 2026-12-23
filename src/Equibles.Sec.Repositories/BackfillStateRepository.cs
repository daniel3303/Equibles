using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class BackfillStateRepository : BaseRepository<BackfillState>
{
    public BackfillStateRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public virtual async Task<BackfillState> GetByName(string name)
    {
        return await GetAll().FirstOrDefaultAsync(s => s.Name == name);
    }

    /// <summary>The rows of one worker's step ledger: its round and its steps.</summary>
    public virtual IQueryable<BackfillState> GetByWorker(string worker)
    {
        var steps = worker + "/";
        return GetAll().Where(s => s.Name == worker || s.Name.StartsWith(steps));
    }
}
