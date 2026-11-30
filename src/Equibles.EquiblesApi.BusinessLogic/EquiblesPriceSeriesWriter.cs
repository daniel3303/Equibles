using System.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.Core.AutoWiring;
using Equibles.Integrations.EquiblesApi.Models;
using Equibles.Yahoo.Data.Models;
using Equibles.Yahoo.Data.Prices;
using Equibles.Yahoo.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquiblesApi.BusinessLogic;

// Stores the daily bars an install fetched from its Equibles account. The account's series is the install's only
// price source for a listing it mirrors, so a whole fetch replaces every stored bar of that listing.
[Service]
public class EquiblesPriceSeriesWriter
{
    // The store keeps four decimals; comparing unrounded fetches would see every bar as changed.
    private const int StoredDecimals = 4;

    private readonly EquityDailyStockPriceRepository _priceRepository;

    public EquiblesPriceSeriesWriter(EquityDailyStockPriceRepository priceRepository)
    {
        _priceRepository = priceRepository;
    }

    public async Task<int> ReplaceSeries(
        EquityListing listing,
        string ticker,
        IReadOnlyCollection<EquiblesDailyBar> bars,
        CancellationToken cancellationToken
    )
    {
        var rows = Storable(listing, ticker, bars);
        await using var transaction = await _priceRepository.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await _priceRepository.GetByListing(listing.Id).ExecuteDeleteAsync(cancellationToken);
        _priceRepository.AddRange(rows);
        listing.PriceHistoryBackfilled = true;
        await _priceRepository.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        return rows.Count;
    }

    // Adds the fetched bars the store lacks and takes volume or intraday revisions of bars it holds. A stored close
    // or adjusted close the fetch disagrees with means the account restated the series (a split, a dividend, a
    // correction): nothing is written, and the caller fetches the whole series again.
    public async Task<RecentBarsMerge> MergeRecent(
        EquityListing listing,
        string ticker,
        IReadOnlyCollection<EquiblesDailyBar> bars,
        CancellationToken cancellationToken
    )
    {
        var rows = Storable(listing, ticker, bars);
        if (rows.Count == 0)
            return new RecentBarsMerge(0, false);
        var from = rows.Min(row => row.Date);
        var stored = await _priceRepository
            .GetByListing(listing.Id)
            .Where(price => price.Date >= from)
            .ToDictionaryAsync(price => price.Date, cancellationToken);

        var restated = rows.Any(row =>
            stored.TryGetValue(row.Date, out var existing)
            && (existing.Close != row.Close || existing.AdjustedClose != row.AdjustedClose)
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
            existing.Open = row.Open;
            existing.High = row.High;
            existing.Low = row.Low;
            existing.Volume = row.Volume;
        }
        await _priceRepository.SaveChanges();
        return new RecentBarsMerge(added, false);
    }

    private static List<EquityDailyStockPrice> Storable(
        EquityListing listing,
        string ticker,
        IEnumerable<EquiblesDailyBar> bars
    ) =>
        bars.Select(bar => new EquityDailyStockPrice
            {
                EquityListingId = listing.Id,
                SourceTicker = ticker,
                Date = bar.Date,
                Open = Math.Round(bar.Open, StoredDecimals),
                High = Math.Round(bar.High, StoredDecimals),
                Low = Math.Round(bar.Low, StoredDecimals),
                Close = Math.Round(bar.Close, StoredDecimals),
                AdjustedClose = Math.Round(bar.AdjustedClose, StoredDecimals),
                Volume = bar.Volume,
            })
            .Where(row =>
                DailyBarGuards.IsValidCandle(row.Open, row.High, row.Low, row.Close, row.Volume)
                && !DailyBarGuards.ExceedsPriceRange(row.AdjustedClose)
            )
            // A page boundary can repeat a session; the unique (listing, date) index allows one.
            .GroupBy(row => row.Date)
            .Select(group => group.First())
            .ToList();
}
