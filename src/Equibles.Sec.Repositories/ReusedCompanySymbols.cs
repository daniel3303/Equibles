using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

/// <summary>
/// Reads the symbols a company took over from a closed one, with the evidence
/// <see cref="CompanySymbolStartRule"/> judges them by. Every caller gets the same answer: the daily
/// check, the pass that moves rows and the fails import.
/// </summary>
public static class ReusedCompanySymbols
{
    /// <summary>
    /// Every active US listing outside <see cref="ReusedSymbolClaims.QueryFundListingIds"/> whose exact
    /// symbol a delisted US listing of another company has too, or only the one given.
    /// </summary>
    public static async Task<List<ReusedCompanySymbol>> Load(
        DbContext dbContext,
        Guid? onlyListingId,
        CancellationToken cancellationToken
    )
    {
        var listings = UsListings(dbContext);
        var funds = ReusedSymbolClaims.QueryFundListingIds(dbContext);
        var active = (
            await listings
                .Where(listing =>
                    listing.Active
                    && listing.DelistedOn == null
                    && (onlyListingId == null || listing.Id == onlyListingId)
                    && !funds.Contains(listing.Id)
                    && listings.Any(closed =>
                        closed.Ticker == listing.Ticker
                        && closed.DelistedOn != null
                        && closed.Security.EquityIssuerId != listing.Security.EquityIssuerId
                    )
                )
                .OrderBy(listing => listing.Ticker)
                .ThenBy(listing => listing.Id)
                .Select(listing => new
                {
                    listing.Id,
                    listing.Security.EquityIssuerId,
                    listing.Ticker,
                })
                .ToListAsync(cancellationToken)
        ).ConvertAll(row => new EquityListingReference(row.Id, row.EquityIssuerId, row.Ticker));
        if (active.Count == 0)
            return [];

        var symbols = active
            .Select(listing => TickerNormalizer.ArchiveSymbol(listing.ListedTicker))
            .Distinct()
            .ToList();
        var spans = (
            await dbContext
                .Set<FailToDeliverCusipSpan>()
                .AsNoTracking()
                .Where(span => symbols.Contains(span.Symbol))
                .OrderBy(span => span.FirstSettledOn)
                .ThenBy(span => span.Cusip)
                .ToListAsync(cancellationToken)
        ).ToLookup(span => span.Symbol, StringComparer.Ordinal);
        var holders = await LoadHolders(
            dbContext,
            active.Select(listing => listing.ListedTicker),
            spans.SelectMany(group => group).Select(span => span.Cusip),
            cancellationToken
        );
        var issuerIds = active.Select(listing => listing.EquityIssuerId).Distinct().ToList();
        var activeCusips = (
            await Claims(dbContext)
                .Where(claim => issuerIds.Contains(claim.EquityIssuerId))
                .ToListAsync(cancellationToken)
        ).ToLookup(claim => claim.EquityIssuerId, claim => claim.Cusip);
        var listingIds = active.Select(listing => listing.EquityListingId).ToArray();
        // Another module owns the prices, so they are read by name.
        var firstPrices = await dbContext
            .Database.SqlQueryRaw<ListingFirstTradingDay>(
                """
                SELECT listing.id AS "EquityListingId", price."Date" AS "FirstTradedOn"
                FROM unnest({0}::uuid[]) AS listing(id)
                CROSS JOIN LATERAL (
                    SELECT p."Date" FROM "EquityDailyStockPrice" AS p
                    WHERE p."EquityListingId" = listing.id
                    ORDER BY p."Date" LIMIT 1
                ) AS price
                """,
                listingIds
            )
            .ToDictionaryAsync(
                day => day.EquityListingId,
                day => (DateOnly?)day.FirstTradedOn,
                cancellationToken
            );

        return active.ConvertAll(listing =>
            CompanySymbolStartRule.Derive(
                listing,
                spans[TickerNormalizer.ArchiveSymbol(listing.ListedTicker)]
                    .Select(span =>
                    {
                        var (holder, closed) = holders.Of(listing, span.Cusip);
                        return new CompanySymbolNumber(
                            span.Cusip,
                            span.FirstSettledOn,
                            span.LastSettledOn,
                            holder,
                            closed
                        );
                    })
                    .ToList(),
                activeCusips[listing.EquityIssuerId],
                firstPrices.GetValueOrDefault(listing.EquityListingId),
                holders.LastDelistedOn(listing)
            )
        );
    }

    /// <summary>What says whose each of the numbers is, for listings with the given symbols.</summary>
    /// <param name="cusips">In upper case, as every writer stores them, so that the indexes serve.</param>
    public static async Task<SymbolNumberHolders> LoadHolders(
        DbContext dbContext,
        IEnumerable<string> tickers,
        IEnumerable<string> cusips,
        CancellationToken cancellationToken
    )
    {
        var symbols = tickers.Distinct().ToList();
        var numbers = cusips.Distinct().ToList();
        var claims = await Claims(dbContext)
            .Where(claim => numbers.Contains(claim.Cusip))
            .Distinct()
            .ToListAsync(cancellationToken);
        var spelled = await UsListings(dbContext)
            .Where(listing => symbols.Contains(listing.Ticker))
            .Select(listing => new
            {
                listing.Ticker,
                listing.Security.EquityIssuerId,
                listing.Id,
                listing.DelistedOn,
            })
            .ToListAsync(cancellationToken);
        return new SymbolNumberHolders(
            claims.ToLookup(
                claim => claim.Cusip,
                claim => claim.EquityIssuerId,
                StringComparer.Ordinal
            ),
            spelled.ToLookup(
                listing => listing.Ticker,
                listing => new SpelledListing(
                    listing.Id,
                    listing.EquityIssuerId,
                    listing.DelistedOn
                ),
                StringComparer.Ordinal
            )
        );
    }

    private static IQueryable<EquityListing> UsListings(DbContext dbContext) =>
        dbContext.Set<EquityListing>().Where(listing => listing.MarketCountryCode == "US");

    // Every stored statement that a number is a company's: its securities, the numbers they had before,
    // and the listings' own evidence, live and retired.
    private static IQueryable<CusipClaim> Claims(DbContext dbContext) =>
        dbContext
            .Set<EquitySecurity>()
            .Where(security => security.Cusip != null)
            .Select(security => new CusipClaim
            {
                Cusip = security.Cusip,
                EquityIssuerId = security.EquityIssuerId,
            })
            .Concat(
                dbContext
                    .Set<EquityIssuerCusipAlias>()
                    .Select(alias => new CusipClaim
                    {
                        Cusip = alias.Cusip,
                        EquityIssuerId = alias.EquityIssuerId,
                    })
            )
            .Concat(
                dbContext
                    .Set<EquityListingCusipEvidence>()
                    .Select(evidence => new CusipClaim
                    {
                        Cusip = evidence.Cusip,
                        EquityIssuerId = evidence.EquityIssuerId,
                    })
            )
            .Concat(
                dbContext
                    .Set<EquityListingRetirementEvidence>()
                    .Where(retired => retired.Cusip != null)
                    .Select(retired => new CusipClaim
                    {
                        Cusip = retired.Cusip,
                        EquityIssuerId = retired.EquityIssuerId,
                    })
            );

    private sealed class CusipClaim
    {
        public string Cusip { get; init; }
        public Guid EquityIssuerId { get; init; }
    }
}
