using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.Data;
using Equibles.Data.Extensions;
using Equibles.Prices.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Prices.Repositories;

public class EquityDailyStockPriceRepository : BaseRepository<EquityDailyStockPrice>
{
    public EquityDailyStockPriceRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>
    /// The US current-primary series only: rows of each company's main US line. Every issuer-level
    /// consumer is a US aggregate, and venue listings are read by listing id, so a verified venue
    /// presentation never leaks its series into a US figure. Legacy rows are never guessed into
    /// the current primary because their source listing is ambiguous.
    /// </summary>
    public virtual IQueryable<EquityDailyStockPrice> GetPrimarySeries()
    {
        // UsEquityDirectory.IsMainUsLine over a whole market of bars: the few stood-in lines are read once as a set, since
        // reaching each bar's issuer made a session's read two thirds slower.
        var stoodIn = DbContext
            .Set<EquityIssuerPresentation>()
            .Where(row =>
                row.PreviousEquityListingId != null
                && row.Listing.MarketCountryCode != null
                && row.Listing.MarketCountryCode != "US"
            )
            .Select(row => row.PreviousEquityListingId.Value);
        return GetAllSeries()
            .Where(p =>
                p.Listing.MarketCountryCode == "US"
                && (p.Listing.Presentation != null || stoodIn.Contains(p.EquityListingId))
            );
    }

    /// <summary>
    /// Every exact price series, including authoritative secondary tickers. The entity maps
    /// only to the isolated exact-listing table, so legacy ambiguous rows are never exposed.
    /// </summary>
    public virtual IQueryable<EquityDailyStockPrice> GetAllSeries()
    {
        return base.GetAll();
    }

    /// <summary>
    /// The stored rows whose adjusted close is no price although the session has one. The two comparisons stay literal:
    /// they are the predicate of the partial index that answers this without reading a history.
    /// </summary>
    public IQueryable<EquityDailyStockPrice> GetUnusableAdjustedCloses() =>
        GetAllSeries().Where(price => price.AdjustedClose <= 0m && price.Close > 0m);

    /// <summary>One bar as last committed, locked until the caller's current transaction completes; null once it is gone.</summary>
    public async Task<EquityDailyStockPrice> GetForUpdate(
        Guid priceId,
        CancellationToken cancellationToken = default
    )
    {
        if (!DbContext.Database.IsRelational())
            return await GetAllSeries()
                .SingleOrDefaultAsync(price => price.Id == priceId, cancellationToken);
        if (DbContext.Database.CurrentTransaction == null)
            throw new InvalidOperationException("GetForUpdate requires an active transaction.");
        return await GetDbSet()
            .FromSqlInterpolated(
                $"""SELECT * FROM "EquityDailyStockPrice" WHERE "Id" = {priceId} FOR UPDATE"""
            )
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>Read native histories by stable listing ID; the result preserves the existing price contract.</summary>
    public IQueryable<EquityDailyStockPrice> GetByListing(Guid listingId) =>
        GetAllSeries().Where(price => price.EquityListingId == listingId);

    public IQueryable<EquityListing> GetUsListingReferences(IEnumerable<Guid> issuerIds) =>
        DbContext
            .Set<EquityListing>()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && issuerIds.Contains(listing.Security.EquityIssuerId)
            );

    public IQueryable<EquityListing> GetUsListingReference(Guid listingId) =>
        DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == listingId && listing.MarketCountryCode == "US");

    public virtual IQueryable<EquityDailyStockPrice> GetUsSeries() =>
        GetAllSeries().Where(price => price.Listing.MarketCountryCode == "US");

    public IQueryable<EquityDailyStockPrice> GetUsSeries(Guid issuerId, string ticker) =>
        GetUsSeries()
            .Where(price =>
                price.Listing.Security.EquityIssuerId == issuerId
                && price.Listing.Ticker == ticker
                && !DbContext
                    .Set<EquityListing>()
                    .Any(other =>
                        other.Id != price.EquityListingId
                        && other.MarketCountryCode == "US"
                        && other.Ticker == ticker
                        && other.Security.EquityIssuerId == issuerId
                    )
            );

    /// <summary>
    /// The series of the issuer's main US line, filtered by the listing id the loaded graph names so
    /// a newest-bars read walks the (listing, date) index.
    /// </summary>
    public IQueryable<EquityDailyStockPrice> GetByStock(EquityIssuer stock)
    {
        var listing = UsEquityDirectory.MainLine(stock);
        if (listing == null)
            return GetPrimarySeries().Where(p => p.Listing.Security.EquityIssuerId == stock.Id);
        var listingId = listing.Id;
        return GetUsSeries().Where(p => p.Listing.Id == listingId);
    }

    /// <summary>
    /// Prices for the exact listed ticker requested on a filer's row, read from the one US listing
    /// the loaded graph names; a ticker two of the filer's US listings share has no series.
    /// </summary>
    public IQueryable<EquityDailyStockPrice> GetByStock(EquityIssuer stock, string ticker) =>
        FindSeriesListingId(stock, ticker) is { } listingId
            ? GetUsSeries().Where(p => p.Listing.Id == listingId)
            : GetAllSeries().Where(_ => false);

    /// <summary>
    /// The listing whose bars <see cref="GetByStock(EquityIssuer, string)"/> reads, or null when the ticker has no series.
    /// </summary>
    public static Guid? FindSeriesListingId(EquityIssuer stock, string ticker)
    {
        var resolvedTicker = SecondaryTickerPolicy.ResolveListedTicker(stock, ticker);
        if (resolvedTicker == null)
            return null;

        var listings = stock.Securities.SelectMany(security => security.Listings);
        if (stock.Presentation?.Listing is { } primary)
            listings = listings.Append(primary);
        var listingIds = listings
            .Where(listing => listing.MarketCountryCode == "US" && listing.Ticker == resolvedTicker)
            .Select(listing => listing.Id)
            .Distinct()
            .Take(2)
            .ToList();
        return listingIds.Count == 1 ? listingIds[0] : null;
    }

    public IQueryable<EquityDailyStockPrice> GetByStock(
        EquityIssuer stock,
        DateOnly startDate,
        DateOnly endDate
    )
    {
        return GetByStock(stock).Where(p => p.Date >= startDate && p.Date <= endDate);
    }

    public IQueryable<EquityDailyStockPrice> GetByStock(
        EquityIssuer stock,
        string ticker,
        DateOnly startDate,
        DateOnly endDate
    )
    {
        return GetByStock(stock, ticker).Where(p => p.Date >= startDate && p.Date <= endDate);
    }

    /// <summary>
    /// Exact-listing rows backed by at least one reported trade. Upstream daily feeds can emit
    /// zero-volume carry-forward candles for a dormant symbol; customer-facing price surfaces
    /// must not present those synthetic rows as a newly settled market price.
    /// </summary>
    public IQueryable<EquityDailyStockPrice> GetTradedByStock(EquityIssuer stock, string ticker)
    {
        return GetByStock(stock, ticker).Where(p => p.Volume > 0);
    }

    /// <summary>One listing's traded rows, the venue counterpart of the ticker-keyed reads above.</summary>
    public IQueryable<EquityDailyStockPrice> GetTradedByListing(Guid listingId) =>
        GetByListing(listingId).Where(p => p.Volume > 0);

    /// <summary>
    /// The newest traded bars of each listing, at most <paramref name="count"/> and dated before
    /// <paramref name="before"/> when it is given, as one indexed lookup per listing.
    /// </summary>
    public IQueryable<EquityDailyStockPrice> GetNewestTraded(
        IReadOnlyCollection<Guid> listingIds,
        int count,
        DateOnly? before = null
    )
    {
        var traded = GetAllSeries().Where(price => price.Volume > 0);
        if (before is { } end)
            traded = traded.Where(price => price.Date < end);
        // The listing's id is projected inside the probe: without a column of the listing there, EF numbers every stored
        // bar of each listing instead of probing the index for the newest ones.
        return DbContext
            .Set<EquityListing>()
            .Where(listing => listingIds.Contains(listing.Id))
            .SelectMany(listing =>
                traded
                    .Where(price => price.EquityListingId == listing.Id)
                    .OrderByDescending(price => price.Date)
                    .Select(price => new { ListingId = listing.Id, Price = price })
                    .Take(count)
            )
            .Select(row => row.Price);
    }

    /// <summary>
    /// The traded closes above zero of several listings, each inside its own window, both ends included. A listing is named
    /// once; the rows come in no order.
    /// </summary>
    public IQueryable<ListingClose> GetTradedCloses(
        IReadOnlyCollection<(Guid ListingId, DateOnly Start, DateOnly End)> windows
    )
    {
        var listingIds = windows.Select(window => window.ListingId).ToList();
        var starts = windows.Select(window => window.Start).ToList();
        var ends = windows.Select(window => window.End).ToList();
        var series = GetAllSeries();
        return DbContext
            .Set<EquityListing>()
            .Where(listing => listingIds.Contains(listing.Id))
            .SelectMany(listing =>
                series
                    .Where(price =>
                        price.EquityListingId == listing.Id
                        && price.Date >= starts[listingIds.IndexOf(listing.Id)]
                        && price.Date <= ends[listingIds.IndexOf(listing.Id)]
                        && price.Volume > 0
                        && price.Close > 0
                    )
                    .Select(price => new ListingClose
                    {
                        EquityListingId = listing.Id,
                        Date = price.Date,
                        Close = price.Close,
                    })
            );
    }

    /// <summary>
    /// Every bar strictly between the two supplied sessions of each listing. One pair per
    /// listing, so a mixed batch never reads across another listing's dates.
    /// </summary>
    public IQueryable<EquityDailyStockPrice> GetBetweenSessions(
        IReadOnlyCollection<(Guid ListingId, DateOnly Previous, DateOnly Latest)> pairs
    )
    {
        var ids = pairs.Select(pair => pair.ListingId).ToList();
        var starts = pairs.Select(pair => pair.Previous).ToList();
        var ends = pairs.Select(pair => pair.Latest).ToList();
        var series = GetAllSeries();
        return DbContext
            .Set<EquityListing>()
            .Where(listing => ids.Contains(listing.Id))
            .SelectMany(listing =>
                series.Where(price =>
                    price.EquityListingId == listing.Id
                    && price.Date > starts[ids.IndexOf(listing.Id)]
                    && price.Date < ends[ids.IndexOf(listing.Id)]
                )
            );
    }

    public IQueryable<EquityDailyStockPrice> GetTradedByStock(EquityIssuer stock)
    {
        return GetByStock(stock).Where(p => p.Volume > 0);
    }

    public IQueryable<EquityDailyStockPrice> GetTradedByStock(
        EquityIssuer stock,
        string ticker,
        DateOnly startDate,
        DateOnly endDate
    )
    {
        return GetTradedByStock(stock, ticker).Where(p => p.Date >= startDate && p.Date <= endDate);
    }

    public IQueryable<EquityDailyStockPrice> GetTradedByStock(
        EquityIssuer stock,
        DateOnly startDate,
        DateOnly endDate
    )
    {
        return GetTradedByStock(stock).Where(p => p.Date >= startDate && p.Date <= endDate);
    }

    public IQueryable<EquityDailyStockPrice> GetTradedByStocks(
        IEnumerable<Guid> stockIds,
        DateOnly startDate,
        DateOnly endDate
    )
    {
        return GetByStocks(stockIds, startDate, endDate).Where(p => p.Volume > 0);
    }

    public IQueryable<EquityDailyStockPrice> GetByStocks(
        IEnumerable<Guid> stockIds,
        DateOnly startDate,
        DateOnly endDate
    )
    {
        return GetPrimarySeries()
            .Where(p =>
                stockIds.Contains(p.Listing.Security.EquityIssuerId)
                && p.Date >= startDate
                && p.Date <= endDate
            );
    }

    public IQueryable<DateOnly> GetLatestDate(EquityIssuer stock)
    {
        return GetByStock(stock).LatestValue(p => p.Date);
    }

    public IQueryable<DateOnly> GetLatestDate(EquityIssuer stock, string ticker)
    {
        return GetByStock(stock, ticker).LatestValue(p => p.Date);
    }

    public IQueryable<DateOnly> GetLatestDateAcrossAllStocks()
    {
        return GetPrimarySeries().LatestValue(p => p.Date);
    }

    /// <summary>
    /// Each listing's newest bar date as one indexed newest-row lookup per listing, never a
    /// grouping of the whole price table.
    /// </summary>
    public IQueryable<ListingLastBar> GetLastBars(IReadOnlyCollection<Guid> listingIds)
    {
        var series = GetAllSeries();
        return DbContext
            .Set<EquityListing>()
            .Where(listing => listingIds.Contains(listing.Id))
            .Select(listing => new ListingLastBar
            {
                EquityListingId = listing.Id,
                Date = series
                    .Where(price => price.EquityListingId == listing.Id)
                    .OrderByDescending(price => price.Date)
                    .Select(price => (DateOnly?)price.Date)
                    .FirstOrDefault(),
            });
    }
}
