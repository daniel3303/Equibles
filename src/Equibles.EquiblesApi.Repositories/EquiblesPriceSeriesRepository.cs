using Equibles.Data;
using Equibles.EquiblesApi.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquiblesApi.Repositories;

public class EquiblesPriceSeriesRepository : BaseRepository<EquiblesPriceSeries>
{
    public EquiblesPriceSeriesRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<EquiblesPriceSeries> GetByListings(IReadOnlyCollection<Guid> listingIds) =>
        GetAll().Where(series => listingIds.Contains(series.EquityListingId));

    // Sets the market value of each mirrored company whose primary listing has one from the account: that value scaled
    // by the listing's latest stored close over its stored close of the valued session. One statement, so a
    // whole-market install updates thousands of companies at once.
    public Task<int> RefreshMarketCaps(CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """
            UPDATE "EquitySecurity" AS security
            SET "MarketCapitalization" = series."MarketCap" * latest."Close" / valued."Close"
            FROM "EquiblesPriceSeries" AS series
            JOIN "EquityIssuerPresentation" AS presentation
                ON presentation."EquityListingId" = series."EquityListingId"
            JOIN "EquityListing" AS listing ON listing."Id" = series."EquityListingId"
            JOIN LATERAL (
                SELECT price."Close"::double precision AS "Close"
                FROM "EquityDailyStockPrice" AS price
                WHERE price."EquityListingId" = series."EquityListingId"
                ORDER BY price."Date" DESC
                LIMIT 1
            ) AS latest ON TRUE
            JOIN LATERAL (
                SELECT price."Close"::double precision AS "Close"
                FROM "EquityDailyStockPrice" AS price
                WHERE price."EquityListingId" = series."EquityListingId"
                  AND price."Date" <= series."MarketCapCloseDate"
                ORDER BY price."Date" DESC
                LIMIT 1
            ) AS valued ON TRUE
            WHERE security."Id" = listing."EquitySecurityId"
              AND series."MarketCap" > 0
              AND valued."Close" > 0
              AND security."MarketCapitalization"
                  IS DISTINCT FROM series."MarketCap" * latest."Close" / valued."Close"
            """,
            cancellationToken
        );
}
