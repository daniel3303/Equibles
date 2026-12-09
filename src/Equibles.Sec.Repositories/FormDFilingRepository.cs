using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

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
    )
    {
        var candidates = accessionNumbers.ToList();
        return GetAll().Where(f => candidates.Contains(f.AccessionNumber));
    }

    /// <summary>Every notice whose primary issuer has this CIK, however it is padded; none for an invalid CIK.</summary>
    public IQueryable<FormDFiling> GetByFilerCik(string cik)
    {
        var padded = CrowdfundingOfferingRepository.PaddedCik(cik);
        return padded == null
            ? GetAll().Where(_ => false)
            : GetAll().Where(f => f.FilerCik == padded);
    }

    public IQueryable<FormDFiling> GetByFileNumber(string fileNumber) =>
        GetAll().Where(f => f.FileNumber == fileNumber);

    /// <summary>
    /// The latest D or D/A of each offering (its file number), as the writers flag it; a notice
    /// whose file number is not yet read stands alone.
    /// </summary>
    public IQueryable<FormDFiling> GetLatestNotices() => GetAll().Where(f => f.IsLatestNotice);

    /// <summary>The latest notice of each offering matching <paramref name="filter"/>, unordered.</summary>
    public IQueryable<FormDFiling> SearchLatestNotices(FormDOfferingFilter filter)
    {
        var query = GetLatestNotices();
        if (filter == null)
            return query;

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var cik = CrowdfundingOfferingRepository.DigitsOnlyCik(filter.Search);
            if (cik != null)
            {
                query = query.Where(f => f.FilerCik == cik);
            }
            else
            {
                foreach (
                    var pattern in SearchTerms.Tokenize(filter.Search).Select(LikePattern.Contains)
                )
                {
                    query = query.Where(f =>
                        EF.Functions.ILike(f.EntityName, pattern, LikePattern.EscapeChar)
                    );
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(filter.IndustryGroup))
        {
            var exact = LikePattern.Escape(filter.IndustryGroup.Trim());
            query = query.Where(f =>
                EF.Functions.ILike(f.IndustryGroup, exact, LikePattern.EscapeChar)
            );
        }

        if (filter.FromDate is { } from)
            query = query.Where(f => f.FilingDate >= from);
        if (filter.ToDate is { } to)
            query = query.Where(f => f.FilingDate <= to);

        return query;
    }
}
