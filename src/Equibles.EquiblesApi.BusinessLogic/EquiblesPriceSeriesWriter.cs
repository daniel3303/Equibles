using System.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.EquiblesApi.Models;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquiblesApi.BusinessLogic;

// Stores the daily bars an install fetched from its Equibles account. The account's series is the install's only
// price source for a listing it mirrors, so a whole fetch replaces every stored bar of that listing.
[Service]
public class EquiblesPriceSeriesWriter
{
    // The store keeps four decimals and Postgres rounds half away from zero; comparing differently rounded fetches
    // would see every bar as changed.
    private const int StoredDecimals = 4;

    private readonly EquityDailyStockPriceRepository _priceRepository;

    public EquiblesPriceSeriesWriter(EquityDailyStockPriceRepository priceRepository)
    {
        _priceRepository = priceRepository;
    }

    public async Task<int> ReplaceSeries(
        EquityListing listing,
        IReadOnlyCollection<EquiblesDailyBar> bars,
        CancellationToken cancellationToken
    )
    {
        var rows = Storable(listing, bars);
        // An empty answer never stands in for a history: replacing with it would delete every stored bar.
        if (rows.Count == 0)
            return 0;
        // Sessions older than the account serves stay when the oldest one it serves agrees with the stored close:
        // they are then on the same split basis. Without that evidence they go, so the series never mixes bases.
        var oldest = rows.MinBy(row => row.Date);
        var storedClose = await _priceRepository
            .GetByListing(listing.Id)
            .Where(price => price.Date == oldest.Date)
            .Select(price => (decimal?)price.Close)
            .FirstOrDefaultAsync(cancellationToken);
        var replaced = _priceRepository.GetByListing(listing.Id);
        if (storedClose is { } close && DailyBarGuards.IsSameSplitBasis(close, oldest.Close))
            replaced = replaced.Where(price => price.Date >= oldest.Date);
        await using var transaction = await _priceRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await replaced.ExecuteDeleteAsync(cancellationToken);
        _priceRepository.AddRange(rows);
        listing.PriceHistoryBackfilled = true;
        await _priceRepository.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        return rows.Count;
    }

    // Adds the fetched bars the store lacks and takes volume or intraday revisions of bars it holds. A stored bar the
    // fetch restates (Restates) means the account restated the series: nothing is written, and the caller fetches the
    // whole series again.
    public async Task<RecentBarsMerge> MergeRecent(
        EquityListing listing,
        IReadOnlyCollection<EquiblesDailyBar> bars,
        CancellationToken cancellationToken
    )
    {
        var rows = Storable(listing, bars);
        if (rows.Count == 0)
            return new RecentBarsMerge(0, false);
        var from = rows.Min(row => row.Date);
        var stored = await _priceRepository
            .GetByListing(listing.Id)
            .Where(price => price.Date >= from)
            .ToDictionaryAsync(price => price.Date, cancellationToken);

        var restated = rows.Any(row =>
            stored.TryGetValue(row.Date, out var existing) && Restates(existing, row)
        );
        if (restated)
            return new RecentBarsMerge(0, true);

        var added = 0;
        foreach (var row in rows)
        {
            if (!stored.TryGetValue(row.Date, out var existing))
            {
                _priceRepository.Add(row);
                added++;
                continue;
            }
            Revise(existing, row);
        }
        await _priceRepository.SaveChanges();
        return new RecentBarsMerge(added, false);
    }

    // Writes one session of many listings from the market's daily file, as MergeRecent does for one listing's recent
    // sessions: a listing whose stored bar the file restates (Restates) was restated by the account, so nothing is
    // written for it and it is returned for a whole fetch.
    public async Task<HashSet<Guid>> MergeDay(
        IReadOnlyCollection<(EquityListing Listing, EquiblesBulkBar Bar)> bars,
        CancellationToken cancellationToken
    )
    {
        var rows = bars.SelectMany(item => Storable(item.Listing, [item.Bar]))
            .GroupBy(row => row.EquityListingId)
            .Select(group => group.First())
            .ToList();
        if (rows.Count == 0)
            return [];
        var date = rows[0].Date;
        if (rows.Any(row => row.Date != date))
            throw new ArgumentException("A market file holds one session.", nameof(bars));
        var listingIds = rows.Select(row => row.EquityListingId).ToList();
        var stored = await _priceRepository
            .GetAllSeries()
            .Where(price => price.Date == date && listingIds.Contains(price.EquityListingId))
            .ToDictionaryAsync(price => price.EquityListingId, cancellationToken);

        var restated = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (!stored.TryGetValue(row.EquityListingId, out var existing))
            {
                _priceRepository.Add(row);
                continue;
            }
            if (Restates(existing, row))
            {
                restated.Add(row.EquityListingId);
                continue;
            }
            Revise(existing, row);
        }
        await _priceRepository.SaveChanges();
        return restated;
    }

    // A stored close or adjusted close the fetch disagrees with means the account restated the series (a split, a
    // dividend, a correction). A session the exchange's own trade feed wrote stays the feed's: another source's rounding
    // of it is no restatement, only a close on another split basis or an adjustment the feed's unadjusted row lacks is,
    // and the whole fetch then restates every session.
    internal static bool Restates(EquityDailyStockPrice stored, EquityDailyStockPrice fetched) =>
        VenuePriceSource.IsVenueOwned(stored)
            ? !DailyBarGuards.IsSameSplitBasis(stored.Close, fetched.Close)
                || (stored.AdjustedClose == stored.Close)
                    != (fetched.AdjustedClose == fetched.Close)
            : stored.Close != fetched.Close || stored.AdjustedClose != fetched.AdjustedClose;

    // Takes the account's volume and intraday revisions of a session it agrees on, except one the feed wrote.
    private static void Revise(EquityDailyStockPrice stored, EquityDailyStockPrice fetched)
    {
        if (VenuePriceSource.IsVenueOwned(stored))
            return;
        stored.Open = fetched.Open;
        stored.High = fetched.High;
        stored.Low = fetched.Low;
        stored.Volume = fetched.Volume;
    }

    private static decimal Round(decimal price) =>
        Math.Round(price, StoredDecimals, MidpointRounding.AwayFromZero);

    // The account answers a listing outside the US in major units (pounds for a London line quoted in pence), and the
    // store keeps each listing's quotation unit, so those prices are divided by its multiplier; a US listing's are
    // served as stored. The source key is the listing's own ticker: a key holding the MIC:TICKER separator would read
    // as a bar its exchange's trade feed wrote (VenuePriceSource).
    private static List<EquityDailyStockPrice> Storable(
        EquityListing listing,
        IEnumerable<EquiblesDailyBar> bars
    )
    {
        var unit = listing.MarketCountryCode == "US" ? 1m : listing.QuoteUnitMultiplier ?? 1m;
        decimal Quoted(decimal price) => Round(unit == 1m ? price : price / unit);
        return bars.Select(bar => new EquityDailyStockPrice
            {
                EquityListingId = listing.Id,
                SourceTicker = listing.Ticker,
                Date = bar.Date,
                Open = bar.Open is { } open ? Quoted(open) : null,
                High = Quoted(bar.High),
                Low = Quoted(bar.Low),
                Close = Quoted(bar.Close),
                AdjustedClose = Quoted(bar.AdjustedClose),
                Volume = bar.Volume,
            })
            .Where(row =>
                // Today's bar can still be the open session, so only settled sessions are stored.
                DailyBarGuards.IsSettledDailyBar(row.Date, DateOnly.FromDateTime(DateTime.UtcNow))
                // The account serves the exchange's published close, which can lie just outside the day's range.
                && (
                    row.Open is { } open
                        ? DailyBarGuards.IsValidPublishedCandle(
                            open,
                            row.High,
                            row.Low,
                            row.Close,
                            row.Volume
                        )
                        : DailyBarGuards.IsValidStoredWithheldOpenBar(
                            row.High,
                            row.Low,
                            row.Close,
                            row.Volume
                        )
                )
                && !DailyBarGuards.ExceedsPriceRange(row.AdjustedClose)
            )
            // A page boundary can repeat a session; the unique (listing, date) index allows one.
            .GroupBy(row => row.Date)
            .Select(group => group.First())
            .ToList();
    }
}
