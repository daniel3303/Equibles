using Equibles.CommonStocks.Data.Helpers;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class CrowdfundingOfferingRepository : BaseRepository<CrowdfundingOffering>
{
    /// <summary>The notices that state an offering's terms: the offering statement and its amendments.</summary>
    public static readonly DocumentType[] OfferingForms = [DocumentType.FormC, DocumentType.FormCa];

    /// <summary>Every Form C family notice, as EDGAR names them.</summary>
    public static readonly DocumentType[] AllForms =
    [
        DocumentType.FormC,
        DocumentType.FormCa,
        DocumentType.FormCu,
        DocumentType.FormCuA,
        DocumentType.FormCar,
        DocumentType.FormCarA,
        DocumentType.FormCtr,
        DocumentType.FormCw,
    ];

    public CrowdfundingOfferingRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<CrowdfundingOffering> GetByAccessionNumbers(
        IReadOnlyCollection<string> accessionNumbers
    )
    {
        var candidates = accessionNumbers.ToList();
        return GetAll().Where(o => candidates.Contains(o.AccessionNumber));
    }

    /// <summary>Every notice a filer made, matched on its CIK however it is padded; none for an invalid CIK.</summary>
    public IQueryable<CrowdfundingOffering> GetByFilerCik(string cik)
    {
        var padded = PaddedCik(cik);
        return padded == null
            ? GetAll().Where(_ => false)
            : GetAll().Where(o => o.FilerCik == padded);
    }

    public IQueryable<CrowdfundingOffering> GetByFileNumber(string fileNumber) =>
        GetAll().Where(o => o.FileNumber == fileNumber);

    public IQueryable<CrowdfundingOffering> GetByIssuerId(Guid issuerId) =>
        GetAll().Where(o => o.EquityIssuerId == issuerId);

    /// <summary>
    /// The latest C or C/A of each offering (its file number), as the writers flag it; a notice
    /// without a file number stands alone.
    /// </summary>
    public IQueryable<CrowdfundingOffering> GetLatestOfferingNotices() =>
        GetAll().Where(o => o.IsLatestNotice);

    /// <summary>The latest notice of each offering matching <paramref name="filter"/>, unordered.</summary>
    public IQueryable<CrowdfundingOffering> SearchLatestOfferings(CrowdfundingOfferingFilter filter)
    {
        var query = GetLatestOfferingNotices();
        if (filter == null)
            return query;

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var cik = DigitsOnlyCik(filter.Search);
            if (cik != null)
            {
                query = query.Where(o => o.FilerCik == cik);
            }
            else
            {
                foreach (
                    var pattern in SearchTerms.Tokenize(filter.Search).Select(LikePattern.Contains)
                )
                {
                    query = query.Where(o =>
                        EF.Functions.ILike(o.IssuerName, pattern, LikePattern.EscapeChar)
                    );
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(filter.FundingPortal))
        {
            var cik = DigitsOnlyCik(filter.FundingPortal);
            if (cik != null)
            {
                query = query.Where(o => o.IntermediaryCik == cik);
            }
            else
            {
                foreach (
                    var pattern in SearchTerms
                        .Tokenize(filter.FundingPortal)
                        .Select(LikePattern.Contains)
                )
                {
                    query = query.Where(o =>
                        EF.Functions.ILike(o.IntermediaryName, pattern, LikePattern.EscapeChar)
                    );
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(filter.SecurityType))
        {
            var exact = LikePattern.Escape(filter.SecurityType.Trim());
            query = query.Where(o =>
                EF.Functions.ILike(o.SecurityType, exact, LikePattern.EscapeChar)
            );
        }

        if (!string.IsNullOrWhiteSpace(filter.State))
        {
            var state = filter.State.Trim().ToUpperInvariant();
            query = query.Where(o => o.StateOrCountry == state);
        }

        if (filter.MinTargetAmount is { } min)
            query = query.Where(o => o.TargetAmount >= min);
        if (filter.MaxTargetAmount is { } max)
            query = query.Where(o => o.TargetAmount <= max);
        if (filter.FromDate is { } from)
            query = query.Where(o => o.FilingDate >= from);
        if (filter.ToDate is { } to)
            query = query.Where(o => o.FilingDate <= to);

        return query;
    }

    /// <summary>A CIK zero-padded to ten digits as EDGAR writes it, or null when it is not a CIK.</summary>
    public static string PaddedCik(string cik) => CikNormalizer.Canonicalize(cik)?.PadLeft(10, '0');

    // A search of digits alone names a CIK; a name never reads as one.
    internal static string DigitsOnlyCik(string search)
    {
        var trimmed = search.Trim();
        return trimmed.Length is > 0 and <= 10 && trimmed.All(char.IsAsciiDigit)
            ? PaddedCik(trimmed)
            : null;
    }
}
