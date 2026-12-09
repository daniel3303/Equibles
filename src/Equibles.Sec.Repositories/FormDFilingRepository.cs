using Equibles.Data;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Repositories;

/// <summary>
/// Form D notices. The issuer is optional (most filers are private), so the repository does not
/// derive from <c>SecFilingRepositoryBase</c>, whose filings always belong to an issuer.
/// </summary>
public class FormDFilingRepository : BaseRepository<FormDFiling>
{
    public FormDFilingRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<FormDFiling> GetByIssuerId(Guid issuerId) =>
        GetAll().Where(f => f.EquityIssuerId == issuerId);

    public IQueryable<FormDFiling> GetByAccessionNumber(string accessionNumber) =>
        GetAll().Where(f => f.AccessionNumber == accessionNumber);

    public IQueryable<FormDFiling> GetByAccessionNumbers(
        IReadOnlyCollection<string> accessionNumbers
    ) => GetAll().Where(f => accessionNumbers.Contains(f.AccessionNumber));

    public IQueryable<FormDFiling> GetRecent(DateOnly since) =>
        GetAll().Where(f => f.FilingDate >= since);

    public IQueryable<FormDFiling> GetByFileNumbers(IReadOnlyCollection<string> fileNumbers) =>
        GetAll().Where(f => f.FileNumber != null && fileNumbers.Contains(f.FileNumber));

    public IQueryable<FormDFiling> GetByFilerCik(string filerCik) =>
        GetAll().Where(f => f.FilerCik == filerCik);

    /// <summary>The newest notice of every offering, so amendments are never counted twice.</summary>
    public IQueryable<FormDFiling> GetLatestNotices() => GetAll().Where(f => f.IsLatestNotice);

    /// <summary>Notices stored before their filer CIK and file number were read.</summary>
    public IQueryable<FormDFiling> GetUnread() => GetAll().Where(f => f.FilerCik == null);

    public IQueryable<FormDFiling> GetUnlinkedByFilerCiks(IReadOnlyCollection<string> filerCiks) =>
        GetAll()
            .Where(f =>
                f.EquityIssuerId == null && f.FilerCik != null && filerCiks.Contains(f.FilerCik)
            );
}
