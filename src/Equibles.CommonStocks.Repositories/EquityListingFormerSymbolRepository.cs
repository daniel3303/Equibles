using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Equibles.CommonStocks.Repositories;

public class EquityListingFormerSymbolRepository : BaseRepository<EquityListingFormerSymbol>
{
    public EquityListingFormerSymbolRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<EquityListingFormerSymbol> GetBySource(string evidenceSource) =>
        GetAll().Where(former => former.EvidenceSource == evidenceSource);

    /// <summary>
    /// A transaction on the financial context, so recorded spans commit together with the import
    /// markers a new or widened span reopens.
    /// </summary>
    public Task<IDbContextTransaction> BeginTransaction(CancellationToken cancellationToken) =>
        DbContext.Database.BeginTransactionAsync(cancellationToken);
}
