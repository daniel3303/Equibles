using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Data.Extensions;
using Equibles.Prices.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CorporateActions.Repositories;

public class CashDividendRepository : BaseRepository<CashDividend>
{
    /// <summary>How far from an ex-date a traded close still speaks for the payment.</summary>
    public const int PriceWitnessWindowDays = 10;

    public CashDividendRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<CashDividend> GetByStock(Guid commonStockId)
    {
        return GetAll().Where(d => d.EquityIssuerId == commonStockId);
    }

    public IQueryable<CashDividend> GetByListing(Guid listingId) =>
        GetAll().Where(row => row.EquityListingId == listingId);

    public IQueryable<CashDividend> GetHistoryByListing(
        Guid listingId,
        DateOnly? startDate = null,
        DateOnly? endDate = null
    )
    {
        var query = GetByListing(listingId);
        if (startDate.HasValue)
            query = query.Where(d => d.ExDate >= startDate.Value);
        if (endDate.HasValue)
            query = query.Where(d => d.ExDate <= endDate.Value);

        return query.OrderByDescending(d => d.ExDate).ThenByDescending(d => d.Id);
    }

    public IQueryable<CashDividend> GetPendingPriceAdjustment()
    {
        return GetAll()
            .Where(d =>
                d.PriceAdjustmentAppliedTime == null
                || d.PriceAdjustmentAppliedAmountPerShare == null
                || d.PriceAdjustmentAppliedAmountPerShare != d.AmountPerShare
            );
    }

    public IQueryable<EquityDailyStockPrice> GetTradedPrices(
        Guid listingId,
        DateOnly startDate,
        DateOnly endDate
    ) =>
        TradedPrices()
            .Where(price =>
                price.EquityListingId == listingId
                && price.Date >= startDate
                && price.Date <= endDate
            );

    /// <summary>
    /// Payments a price feed or an external reference states at or above the last traded close before their ex-date.
    /// The caller judges each: a closing line's payment can lie there.
    /// </summary>
    public IQueryable<CashDividend> GetNotBelowPreviousClose(
        DateOnly startDate,
        DateOnly endDate
    ) =>
        GetAll()
            .Where(dividend =>
                dividend.EquityListingId != null
                && dividend.ExDate >= startDate
                && dividend.ExDate <= endDate
                && (
                    dividend.Source == CashDividendSource.ChartFeed
                    || dividend.Source == CashDividendSource.External
                )
                && TradedPrices()
                    .Where(price =>
                        price.EquityListingId == dividend.EquityListingId
                        && price.Date < dividend.ExDate
                        && price.Date >= dividend.ExDate.AddDays(-PriceWitnessWindowDays)
                    )
                    .OrderByDescending(price => price.Date)
                    .Select(price => (decimal?)price.Close)
                    .FirstOrDefault() * (dividend.Listing.QuoteUnitMultiplier ?? 1m)
                    <= dividend.AmountPerShare
            );

    public IQueryable<CashDividendRefusal> GetRefusals() => DbContext.Set<CashDividendRefusal>();

    public IQueryable<CashDividendRefusal> GetRefusalsByListing(Guid listingId) =>
        GetRefusals().Where(refusal => refusal.EquityListingId == listingId);

    public void AddRefusal(CashDividendRefusal refusal) =>
        DbContext.Set<CashDividendRefusal>().Add(refusal);

    public void DeleteRefusals(IEnumerable<CashDividendRefusal> refusals) =>
        DbContext.Set<CashDividendRefusal>().RemoveRange(refusals);

    private IQueryable<EquityDailyStockPrice> TradedPrices() =>
        DbContext.Set<EquityDailyStockPrice>().Where(price => price.Volume > 0 && price.Close > 0);

    /// <summary>
    /// Loads and locks the selected dividend rows until the caller's transaction completes.
    /// </summary>
    public async Task<List<CashDividend>> GetForUpdate(
        IEnumerable<Guid> cashDividendIds,
        CancellationToken cancellationToken = default
    )
    {
        var ids = cashDividendIds.Distinct().ToArray();
        if (ids.Length == 0)
            return [];

        if (!DbContext.Database.IsRelational())
        {
            return await GetAll()
                .Where(dividend => ids.Contains(dividend.Id))
                .ToListAsync(cancellationToken);
        }

        if (DbContext.Database.CurrentTransaction == null)
            throw new InvalidOperationException("GetForUpdate requires an active transaction.");

        return await GetDbSet()
            .FromSqlInterpolated(
                $"""SELECT * FROM "CashDividend" WHERE "Id" = ANY({ids}) FOR UPDATE"""
            )
            .ToListAsync(cancellationToken);
    }
}
