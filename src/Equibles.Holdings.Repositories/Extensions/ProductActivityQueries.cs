using Equibles.CommonStocks.Data.Models;
using Equibles.Holdings.Data.Extensions;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories.Extensions;

public static class ProductActivityQueries
{
    /// <summary>
    /// Quarter-over-quarter 13F value and filer counts of every ranked security of the issuers
    /// that have an exchange-traded product; an issuer without one ranks by its issuer row. The
    /// figures follow the issuer aggregates of the same lane (GetQuarterlyActivity and
    /// GetQuarterlyActivityCombined, with their churn), one security at a time.
    /// </summary>
    public static async Task<List<ProductActivity>> LoadProductActivity(
        this DbContext dbContext,
        DateOnly current,
        DateOnly previous,
        bool combined,
        CancellationToken cancellationToken
    )
    {
        var products = await dbContext.LoadProductListings(current, cancellationToken);
        if (products.Count == 0)
            return [];

        var activity = await dbContext
            .GetProductActivity(
                current,
                previous,
                combined,
                products.Keys.Select(symbol => symbol.EquityIssuerId).Distinct().ToArray(),
                products.Keys.Select(symbol => symbol.EquityIssuerId + symbol.Ticker).ToArray()
            )
            .ToListAsync(cancellationToken);
        foreach (var security in activity.Where(row => row.ProductTicker != null))
            security.EquityListingId = products[(security.EquityIssuerId, security.ProductTicker)];
        return activity;
    }

    // The US listings that rank on their own: every line the reference directory has listed as an
    // exchange-traded product, retired ones included, and every line of an issuer presented by
    // one, since a fund trust has no company stock for a closed fund to rank with. A symbol two
    // listings of one issuer have used names the one that was trading at the quarter end: of
    // those not ended before it, the first to end.
    private static async Task<
        Dictionary<(Guid EquityIssuerId, string Ticker), Guid>
    > LoadProductListings(
        this DbContext dbContext,
        DateOnly reportDate,
        CancellationToken cancellationToken
    )
    {
        var listings = await (
            from listing in dbContext.Set<EquityListing>()
            join security in dbContext.Set<EquitySecurity>()
                on listing.EquitySecurityId equals security.Id
            where
                listing.MarketCountryCode == "US"
                && (
                    listing.IsReferenceListed
                    || listing.WasReferenceListed
                    || dbContext
                        .Set<EquityIssuerPresentation>()
                        .Any(presentation =>
                            presentation.EquityIssuerId == security.EquityIssuerId
                            && (
                                presentation.Listing.IsReferenceListed
                                || presentation.Listing.WasReferenceListed
                            )
                        )
                )
            select new
            {
                listing.Id,
                security.EquityIssuerId,
                listing.Ticker,
                listing.Active,
                listing.DelistedOn,
            }
        ).ToListAsync(cancellationToken);
        return listings
            .GroupBy(listing => (listing.EquityIssuerId, listing.Ticker))
            .ToDictionary(
                symbol => symbol.Key,
                symbol =>
                    symbol
                        .OrderBy(listing => listing.DelistedOn < reportDate)
                        .ThenBy(listing => listing.DelistedOn ?? DateOnly.MaxValue)
                        .ThenByDescending(listing => listing.Active)
                        .ThenBy(listing => listing.Id)
                        .First()
                        .Id
            );
    }

    // The rows collapse to one per filer and security first, so every count is a plain count and
    // the filer sets are probed once per filer, not once per position. A product symbol is probed
    // as one value, issuer and ticker together: joined on the pair, the planner merged on the
    // issuer alone and compared every position of a fund trust with each of its hundreds of funds.
    // The symbols are a subquery, which PostgreSQL hashes; as an array parameter it walked the
    // thousands of symbols for every position.
    private static IQueryable<ProductActivity> GetProductActivity(
        this DbContext dbContext,
        DateOnly current,
        DateOnly previous,
        bool combined,
        Guid[] issuerIds,
        string[] productSymbols
    )
    {
        var symbols = dbContext.Database.SqlQuery<string>(
            $"""SELECT unnest({productSymbols}) AS "Value" """
        );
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
                    && EF.Parameter(issuerIds).Contains(holding.EquityIssuerId)
                    && holding.Issuer.Presentation.Listing.Active
                )
                .AsActivityLegs()
            join issuer in dbContext.Set<EquityIssuer>() on holding.EquityIssuerId equals issuer.Id
            let ticker = holding.ListedTicker ?? issuer.Presentation.Listing.Ticker
            group holding by new
            {
                holding.EquityIssuerId,
                ProductTicker = symbols.Contains(holding.EquityIssuerId.ToString() + ticker)
                    ? ticker
                    : null,
                holding.InstitutionalHolderId,
            } into filer
            select new
            {
                filer.Key.EquityIssuerId,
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
            .GroupBy(position => new { position.EquityIssuerId, position.ProductTicker })
            .Select(security => new ProductActivity
            {
                EquityIssuerId = security.Key.EquityIssuerId,
                ProductTicker = security.Key.ProductTicker,
                // The open window carries a filer that has not filed yet at its prior position.
                CurrentValue = security.Sum(p =>
                    p.CurrentValue + (combined && !p.FiledCurrent ? p.PreviousValue : 0L)
                ),
                PreviousValue = security.Sum(p => p.PreviousValue),
                UnmatchedCurrentValue = security.Sum(p =>
                    (p.ComparedCurrent ? 0L : p.CurrentValue)
                    + (combined && !p.FiledCurrent && p.MovedPredecessor ? p.PreviousValue : 0L)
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
