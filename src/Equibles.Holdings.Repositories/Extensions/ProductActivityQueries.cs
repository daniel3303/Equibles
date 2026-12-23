using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.Data.Extensions;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories.Extensions;

public static class ProductActivityQueries
{
    // The US listings that rank on their own: every line the reference directory has listed as an
    // exchange-traded product, retired ones included, and every line of an issuer presented by
    // one, since a fund trust has no company stock for a closed fund to rank with. A symbol two
    // listings of one issuer have used names the one that was trading at the quarter end: of
    // those not ended before it, the first to end.
    private static IQueryable<EquityListing> ProductListings(
        this DbContext dbContext,
        DateOnly reportDate
    ) =>
        dbContext
            .Set<EquityListing>()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && (
                    listing.IsReferenceListed
                    || listing.WasReferenceListed
                    || listing.Security.Issuer.Presentation.Listing.IsReferenceListed
                    || listing.Security.Issuer.Presentation.Listing.WasReferenceListed
                )
            )
            .GroupBy(listing => new { listing.Security.EquityIssuerId, listing.Ticker })
            .Select(symbol =>
                symbol
                    .OrderBy(listing => listing.DelistedOn < reportDate ? 1 : 0)
                    .ThenBy(listing => listing.DelistedOn == null ? 1 : 0)
                    .ThenBy(listing => listing.DelistedOn)
                    .ThenByDescending(listing => listing.Active)
                    .ThenBy(listing => listing.Id)
                    .First()
            );

    /// <summary>
    /// Quarter-over-quarter 13F value and filer counts of every ranked security of the issuers
    /// that have an exchange-traded product; an issuer without one ranks by its issuer row. The
    /// figures follow the issuer aggregates of the same lane (GetQuarterlyActivity and
    /// GetQuarterlyActivityCombined, with their churn), one security at a time.
    /// </summary>
    /// <remarks>
    /// The rows collapse to one per filer and security first, so every count is a plain count and
    /// the filer sets are probed once per filer, not once per position.
    /// </remarks>
    public static IQueryable<ProductActivity> GetProductActivity(
        this DbContext dbContext,
        DateOnly current,
        DateOnly previous,
        bool combined
    )
    {
        var products = dbContext.ProductListings(current);
        var filedCurrent = dbContext.Filed13FHolderIds(current);
        var filedPrevious = dbContext.Filed13FHolderIds(previous);
        var comparedCurrent = dbContext.Compared13FHolderIds(current, previous);
        var comparedPrevious = dbContext.Compared13FHolderIds(previous, current);
        var movedPredecessors = dbContext
            .ComparableSuccessionsAcross(current, previous)
            .Select(succession => succession.PredecessorHolderId);

        var positions =
            from holding in dbContext
                .Set<InstitutionalHolding>()
                .TagWithCallSite()
                .Where(holding =>
                    (holding.ReportDate == current || holding.ReportDate == previous)
                    && holding.FilingType == FilingType.Form13F
                    && holding.Issuer.Presentation.Listing.Active
                    && dbContext
                        .Set<EquityListing>()
                        .Any(listing =>
                            listing.Security.EquityIssuerId == holding.EquityIssuerId
                            && listing.MarketCountryCode == "US"
                            && (listing.IsReferenceListed || listing.WasReferenceListed)
                        )
                )
                .AsActivityLegs()
            join issuer in dbContext.Set<EquityIssuer>() on holding.EquityIssuerId equals issuer.Id
            join product in products
                on new
                {
                    holding.EquityIssuerId,
                    Ticker = holding.ListedTicker ?? issuer.Presentation.Listing.Ticker,
                } equals new { product.Security.EquityIssuerId, product.Ticker }
                into matches
            from product in matches.DefaultIfEmpty()
            group holding by new
            {
                holding.EquityIssuerId,
                EquityListingId = (Guid?)product.Id,
                ProductTicker = product.Ticker,
                holding.InstitutionalHolderId,
            } into filer
            select new
            {
                filer.Key.EquityIssuerId,
                filer.Key.EquityListingId,
                filer.Key.ProductTicker,
                filer.Key.InstitutionalHolderId,
                CurrentValue = filer.Sum(leg => leg.ReportDate == current ? leg.Value : 0L),
                PreviousValue = filer.Sum(leg => leg.ReportDate == previous ? leg.Value : 0L),
                HasCurrent = filer.Max(leg => leg.ReportDate == current ? 1 : 0),
                HasPrevious = filer.Max(leg => leg.ReportDate == previous ? 1 : 0),
            };

        return positions
            .Select(position => new
            {
                position.EquityIssuerId,
                position.EquityListingId,
                position.ProductTicker,
                position.CurrentValue,
                position.PreviousValue,
                position.HasCurrent,
                position.HasPrevious,
                FiledCurrent = filedCurrent.Contains(position.InstitutionalHolderId),
                FiledPrevious = filedPrevious.Contains(position.InstitutionalHolderId),
                ComparedCurrent = comparedCurrent.Contains(position.InstitutionalHolderId),
                ComparedPrevious = comparedPrevious.Contains(position.InstitutionalHolderId),
                MovedPredecessor = movedPredecessors.Contains(position.InstitutionalHolderId),
            })
            .GroupBy(position => new
            {
                position.EquityIssuerId,
                position.EquityListingId,
                position.ProductTicker,
            })
            .Select(security => new ProductActivity
            {
                EquityIssuerId = security.Key.EquityIssuerId,
                EquityListingId = security.Key.EquityListingId,
                ProductTicker = security.Key.ProductTicker,
                // The open window carries a filer that has not filed yet at its prior position.
                CurrentValue = security.Sum(p =>
                    p.CurrentValue + (combined && !p.FiledCurrent ? p.PreviousValue : 0L)
                ),
                PreviousValue = security.Sum(p => p.PreviousValue),
                UnmatchedCurrentValue = security.Sum(p =>
                    (p.ComparedCurrent ? 0L : p.CurrentValue)
                    + (
                        combined && !p.FiledCurrent && p.MovedPredecessor ? p.PreviousValue : 0L
                    )
                ),
                UnmatchedPreviousValue = security.Sum(p =>
                    combined || p.ComparedPrevious ? 0L : p.PreviousValue
                ),
                CurrentFilerCount = security.Count(p =>
                    p.HasCurrent == 1 || (combined && p.HasPrevious == 1 && !p.FiledCurrent)
                ),
                PreviousFilerCount = security.Count(p => p.HasPrevious == 1),
                NewFilerCount = security.Count(p =>
                    p.HasCurrent == 1 && p.HasPrevious == 0 && p.FiledPrevious
                ),
                SoldOutFilerCount = security.Count(p =>
                    p.HasPrevious == 1 && p.HasCurrent == 0 && p.FiledCurrent
                ),
            });
    }
}
