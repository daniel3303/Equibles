using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

public class CrowdfundingOfferingRepository : BaseRepository<CrowdfundingOffering>
{
    public CrowdfundingOfferingRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<CrowdfundingOffering> GetByAccessionNumbers(
        IReadOnlyCollection<string> accessionNumbers
    ) => GetAll().Where(o => accessionNumbers.Contains(o.AccessionNumber));

    /// <summary>Every notice of one offering: its statement, amendments, updates and reports.</summary>
    public IQueryable<CrowdfundingOffering> GetByFileNumber(string fileNumber) =>
        GetAll().Where(o => o.FileNumber == fileNumber);

    public IQueryable<CrowdfundingOffering> GetByFileNumbers(
        IReadOnlyCollection<string> fileNumbers
    ) => GetAll().Where(o => o.FileNumber != null && fileNumbers.Contains(o.FileNumber));

    public IQueryable<CrowdfundingOffering> GetByFilerCik(string filerCik) =>
        GetAll().Where(o => o.FilerCik == filerCik);

    public IQueryable<CrowdfundingOffering> GetByIssuerId(Guid issuerId) =>
        GetAll().Where(o => o.EquityIssuerId == issuerId);

    /// <summary>The newest notice stating each offering's terms, so restatements are never counted twice.</summary>
    public IQueryable<CrowdfundingOffering> GetLatestNotices() =>
        GetAll().Where(o => o.IsLatestNotice);

    public IQueryable<CrowdfundingOffering> GetUnlinkedByFilerCiks(
        IReadOnlyCollection<string> filerCiks
    ) =>
        GetAll()
            .Where(o =>
                o.EquityIssuerId == null && o.FilerCik != null && filerCiks.Contains(o.FilerCik)
            );
}
