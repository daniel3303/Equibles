using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Data.Extensions;

public static class CrowdfundingOfferingQueryOrderExtensions
{
    public static IOrderedQueryable<CrowdfundingOffering> OrderNewestFirst(
        this IQueryable<CrowdfundingOffering> query
    ) =>
        query
            .OrderByDescending(offering => offering.FilingDate)
            .ThenBy(offering => offering.AccessionNumber)
            .ThenBy(offering => offering.Id);
}
