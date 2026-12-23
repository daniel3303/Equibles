using Equibles.CommonStocks.Data.Extensions;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Data.Extensions;
using Equibles.Finra.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.Repositories;

public class ShortInterestRepository : BaseRepository<ShortInterest>
{
    public ShortInterestRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<ShortInterest> GetByListingId(Guid listingId, DateOnly date) =>
        GetHistoryByListingId(listingId).Where(row => row.SettlementDate == date);

    public IQueryable<ShortInterest> GetHistoryByListingId(Guid listingId) =>
        GetAll().Where(row => row.EquityListingId == listingId);

    public IQueryable<ShortInterest> GetByStock(EquityIssuer stock, DateOnly date) =>
        GetHistoryByStock(stock).Where(row => row.SettlementDate == date);

    public IQueryable<ShortInterest> GetByListing(
        EquityIssuer stock,
        string listedTicker,
        DateOnly date
    ) => GetHistoryByListing(stock, listedTicker).Where(row => row.SettlementDate == date);

    public IQueryable<ShortInterest> GetHistoryByStock(EquityIssuer stock)
    {
        var mainLine = DbContext.MainLineId(stock.Id);
        return GetAll().Where(row => row.EquityListingId == mainLine.FirstOrDefault());
    }

    public virtual IQueryable<ShortInterest> GetHistoryByListing(
        EquityIssuer stock,
        string listedTicker
    )
    {
        var listingIds = DbContext
            .Set<EquityListing>()
            .Where(row =>
                row.Security.EquityIssuerId == stock.Id
                && row.MarketCountryCode == "US"
                && row.Ticker == listedTicker
            )
            .Select(row => (Guid?)row.Id);
        // Equality with a scalar listing id lets the planner walk (EquityListingId, date) in
        // order, so a latest-N read stops after N rows instead of sorting the listing's history.
        return GetAll()
            .Where(row =>
                listingIds.Count() == 1 && row.EquityListingId == listingIds.FirstOrDefault()
            );
    }

    public IQueryable<DateOnly> GetLatestSettlementDate()
    {
        return GetAll().LatestValue(s => s.SettlementDate);
    }

    public IQueryable<ShortInterest> GetBySettlementDate(DateOnly settlementDate)
    {
        return GetAll().Where(s => s.SettlementDate == settlementDate);
    }

    /// <summary>
    /// The settlement's rows of the US directory's listings. A foreign company's over-the-counter
    /// line files rows too, sometimes under the ticker of a US listing of the same issuer, so a
    /// market-wide reader that matches rows by issuer and ticker starts here.
    /// </summary>
    public IQueryable<ShortInterest> GetUsBySettlementDate(DateOnly settlementDate) =>
        GetBySettlementDate(settlementDate).Where(s => s.Listing.MarketCountryCode == "US");

    public IQueryable<DateOnly> GetAllSettlementDates()
    {
        // A plain SELECT DISTINCT "SettlementDate" scans the entire SettlementDate
        // index (one entry per row, ~hundreds of thousands), so it is slow and spikes
        // when the buffer cache is cold. The settlement dates are a tiny set (a few
        // hundred), so we walk them with a loose index ("skip") scan instead: jump to
        // the newest date, then repeatedly fetch the next-lower one via the same
        // IX_ShortInterest_SettlementDate index. That touches only one index entry per
        // distinct date. Returned newest-first; callers need not re-sort.
        if (!DbContext.Database.IsRelational())
        {
            // Non-relational providers (e.g. the in-memory provider used in tests)
            // cannot run raw SQL — fall back to the equivalent DISTINCT query.
            return GetAll().Select(s => s.SettlementDate).Distinct().OrderByDescending(d => d);
        }

        return DbContext.Database.SqlQueryRaw<DateOnly>(
            """
            WITH RECURSIVE "dates" AS (
                SELECT (
                    SELECT "SettlementDate"
                    FROM "ShortInterest"
                    ORDER BY "SettlementDate" DESC
                    LIMIT 1
                ) AS "Value"
                UNION ALL
                SELECT (
                    SELECT "SettlementDate"
                    FROM "ShortInterest"
                    WHERE "SettlementDate" < "dates"."Value"
                    ORDER BY "SettlementDate" DESC
                    LIMIT 1
                ) AS "Value"
                FROM "dates"
                WHERE "dates"."Value" IS NOT NULL
            )
            SELECT "Value" FROM "dates" WHERE "Value" IS NOT NULL
            """
        );
    }

    public IQueryable<Guid> GetStockIdsBySettlementDate(DateOnly settlementDate)
    {
        return GetAll()
            .Where(s => s.SettlementDate == settlementDate)
            .Select(s => s.Listing.Security.EquityIssuerId);
    }

    public IQueryable<Guid> GetListingIdsBySettlementDate(DateOnly settlementDate) =>
        GetAll().Where(s => s.SettlementDate == settlementDate).Select(s => s.EquityListingId);
}
