using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

/// <summary>Read access to stored Schedule 13D/13G cover-page filing details.</summary>
public class BeneficialOwnershipFilingDetailRepository : BaseRepository<BeneficialOwnershipFiling>
{
    // A filing without a title keeps one of these for good: nothing will read it again.
    private static readonly ClassTitleReadStatus?[] FinalWithoutTitle =
    [
        ClassTitleReadStatus.NotStated,
        ClassTitleReadStatus.Refused,
        ClassTitleReadStatus.Abandoned,
    ];

    public BeneficialOwnershipFilingDetailRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<BeneficialOwnershipFiling> GetIssuerSuppliedShareCounts(
        IReadOnlyCollection<string> canonicalIssuerCiks
    ) =>
        GetAll()
            .Where(filing =>
                !filing.IsUnreadable
                && filing.IssuerCik != null
                && canonicalIssuerCiks.Contains(filing.IssuerCik)
                && filing.IssuerSuppliedSharesOutstanding != null
                && filing.IssuerSuppliedSharesOutstanding > 0
                && filing.IssuerSuppliedSharesOutstandingAsOf != null
            );

    /// <summary>
    /// The filings whose share class title is still open: never read for it, or due another read
    /// after a failure. One that holds a share count without a title is open whatever its status,
    /// since the count cannot be used without the title. With <see cref="CountFinalWithoutTitle"/>
    /// this covers every filing without a title exactly once.
    /// </summary>
    public IQueryable<BeneficialOwnershipFiling> GetPendingClassTitles() =>
        GetAll()
            .Where(filing =>
                filing.SecuritiesClassTitle == null
                && (
                    filing.IssuerSuppliedSharesOutstanding != null
                    || !FinalWithoutTitle.Contains(filing.ClassTitleReadStatus)
                )
            );

    /// <summary>
    /// How many filings ended without a title, by final status. Every final status has an entry,
    /// zero included.
    /// </summary>
    public async Task<Dictionary<ClassTitleReadStatus, int>> CountFinalWithoutTitle(
        CancellationToken cancellationToken
    )
    {
        var counts = await GetAll()
            .Where(filing =>
                filing.SecuritiesClassTitle == null
                && filing.IssuerSuppliedSharesOutstanding == null
                && FinalWithoutTitle.Contains(filing.ClassTitleReadStatus)
            )
            .GroupBy(filing => filing.ClassTitleReadStatus)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.Status.Value, row => row.Count, cancellationToken);
        return FinalWithoutTitle
            .OfType<ClassTitleReadStatus>()
            .ToDictionary(status => status, status => counts.GetValueOrDefault(status));
    }
}
