using System.Linq.Expressions;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// Loads exact-listing price returns. A captured split across an actual holding or benchmark
/// comparison makes the result unavailable unless <see cref="CertifiedSplitBasis"/> certifies
/// that the listing's stored series was rebased across it, or the caller accepts a partial result
/// and the holding is only a trace of the portfolio.
/// </summary>
[Service]
public class BacktestPriceLoader
{
    // Forward-fill needs a few trading days of pre-window history so day-zero resolves to the
    // last close even on a weekend or holiday.
    public const int PriceLookbackDays = 14;

    // Bound both expression depth and SQL size. Large multi-quarter portfolios can contain
    // thousands of exact listing keys; one left-deep OR tree risks translator/plan recursion.
    internal const int ListingQueryBatchSize = 64;

    private readonly EquityDailyStockPriceRepository _priceRepository;
    private readonly EquityIssuerRepository _stockRepository;
    private readonly StockSplitRepository _splitRepository;
    private readonly BacktestPriceSeriesCache _seriesCache;

    public BacktestPriceLoader(
        EquityDailyStockPriceRepository priceRepository,
        EquityIssuerRepository stockRepository,
        StockSplitRepository splitRepository,
        BacktestPriceSeriesCache seriesCache
    )
    {
        _priceRepository = priceRepository;
        _stockRepository = stockRepository;
        _splitRepository = splitRepository;
        _seriesCache = seriesCache;
    }

    /// <summary>
    /// Runs a price-return backtest over raw closes. The result intentionally excludes dividends;
    /// callers must label it price return rather than total return. Only a surface that shows
    /// <see cref="BacktestLeftOut.Note"/> beside the figures asks for
    /// <paramref name="allowPartial"/>: scores, rankings and blends of several filers never do.
    /// </summary>
    public async Task<BacktestResult> RunBacktest(
        IReadOnlyList<BacktestQuarterSnapshot> snapshots,
        EquityIssuer benchmarkStock,
        string benchmarkListedTicker,
        DateOnly from,
        DateOnly to,
        bool allowPartial = false,
        CancellationToken cancellationToken = default
    )
    {
        static bool NeedsPrice(BacktestPosition position) =>
            !position.IsOption && position.Value > 0;

        var requested = snapshots
            .SelectMany(snapshot => snapshot.Positions)
            .Where(NeedsPrice)
            .Select(position => new RequestedListing(position.CommonStockId, position.ListedTicker))
            .Distinct()
            .ToList();

        var stockIds = requested
            .Select(request => request.CommonStockId)
            .Append(benchmarkStock.Id)
            .Distinct()
            .ToArray();
        var primaryTickers = await _stockRepository
            .GetByIds(stockIds)
            .Select(stock => new { stock.Id, Ticker = UsEquityDirectory.MainLine(stock).Ticker })
            .ToDictionaryAsync(stock => stock.Id, stock => stock.Ticker, cancellationToken);

        var listingKeys = requested
            .Where(request => primaryTickers.ContainsKey(request.CommonStockId))
            .Select(request => new ListingKey(
                request.CommonStockId,
                NormalizeTicker(request.ListedTicker ?? primaryTickers[request.CommonStockId])
            ))
            .Distinct()
            .ToList();
        var benchmarkKey = new ListingKey(
            benchmarkStock.Id,
            NormalizeTicker(benchmarkListedTicker)
        );
        if (!listingKeys.Contains(benchmarkKey))
            listingKeys.Add(benchmarkKey);

        var priceWindowFrom = PriceWindowStart(from);
        var splits = await SplitsInWindow(stockIds, priceWindowFrom, to)
            .ToListAsync(cancellationToken);
        var splitsByIssuer = new IssuerSplitIndex(splits);

        var uncertifiedSplits = new Dictionary<ListingKey, BacktestBlockingSplit[]>();
        foreach (var key in listingKeys)
        {
            var scoped = CertifiedSplitBasis.RemainingBoundaries(
                PriceSeriesSplitScope.ForPriceComparison(
                    splitsByIssuer.For(key.CommonStockId),
                    key.ListedTicker
                ),
                key.ListedTicker
            );
            uncertifiedSplits[key] = scoped
                .Select(split => new BacktestBlockingSplit(key.ListedTicker, split.EffectiveDate))
                .Distinct()
                .ToArray();
        }

        var requestedKeys = listingKeys.ToHashSet();
        var mappings = await _priceRepository
            .GetUsListingReferences(listingKeys.Select(key => key.CommonStockId).Distinct())
            .Select(mapping => new ListingReference(
                mapping.Security.EquityIssuerId,
                mapping.Ticker,
                mapping.Id,
                mapping.EquitySecurityId,
                mapping.Active,
                mapping.DelistedOn,
                mapping.WasReferenceListed
            ))
            .ToListAsync(cancellationToken);
        // A symbol two of the issuer's US listings carry names no single series, so it maps to
        // none and its holdings stay under the strict rules.
        var listingByKey = mappings
            .GroupBy(mapping => new ListingKey(
                mapping.CommonStockId,
                NormalizeTicker(mapping.ListedTicker)
            ))
            .Where(group => group.Count() == 1 && requestedKeys.Contains(group.Key))
            .ToDictionary(group => group.Key, group => group.Single());
        var stockByListing = listingByKey
            .Values.GroupBy(mapping => mapping.EquityListingId)
            .ToDictionary(group => group.Key, group => group.First().CommonStockId);
        var loaded = await LoadListingSeries(
            stockByListing,
            priceWindowFrom,
            to,
            splitsByIssuer,
            cancellationToken
        );
        var endsByListing = await LoadVerifiedEnds(
            listingByKey,
            mappings.ToLookup(mapping => mapping.CommonStockId),
            primaryTickers,
            loaded,
            to,
            cancellationToken
        );
        var closesByListing = new Dictionary<ListingKey, BacktestListingCloses>();
        var segmentsByKey = loaded
            .SelectMany(listing =>
                listing.Series.Segments.Select(segment =>
                    (
                        Key: new ListingKey(
                            listing.CommonStockId,
                            NormalizeTicker(segment.SourceTicker)
                        ),
                        Segment: segment
                    )
                )
            )
            .Where(entry => requestedKeys.Contains(entry.Key))
            .GroupBy(entry => entry.Key, entry => entry.Segment);
        foreach (var segments in segmentsByKey)
        {
            var closes = BacktestListingCloses.Create(
                segments.ToList(),
                to,
                uncertifiedSplits[segments.Key],
                endsByListing.GetValueOrDefault(segments.Key)
            );
            if (closes != null)
                closesByListing[segments.Key] = closes;
        }

        if (!closesByListing.TryGetValue(benchmarkKey, out var benchmarkCloses))
            return null;

        // The first loaded bar of each listing under any symbol its rows were written under: a
        // bar under an earlier symbol proves the listing traded, so its holding is not unpriced.
        // The cache can hold bars after this window's end, which prove nothing for it.
        var firstBarByListing = loaded
            .Where(listing => listing.Series.FirstDate <= to)
            .ToDictionary(
                listing => listing.EquityListingId,
                listing => listing.Series.FirstDate.Value
            );
        // A holding whose listing has no usable close on the day the clone would buy it is left
        // out of that rebalance and coverage counts it as untracked: a delisted company whose
        // history the price source no longer serves, a line priced only from a later date, or a
        // listing that has no price yet. Refusing or shortening the window for it would hide
        // every other holding's return; once its prices are stored the next run buys it.
        foreach (var snapshot in snapshots)
        {
            var rebalanceDate = HoldingsBacktestCalculator.RebalanceDateOf(snapshot.ReportDate);
            var buyDate = rebalanceDate > from ? rebalanceDate : from;
            foreach (var position in snapshot.Positions)
            {
                position.ListingEnded = false;
                position.Unpriced =
                    NeedsPrice(position)
                    && primaryTickers.TryGetValue(position.CommonStockId, out var primary)
                    && IsUnpriced(
                        new ListingKey(
                            position.CommonStockId,
                            NormalizeTicker(position.ListedTicker ?? primary)
                        ),
                        buyDate
                    );
            }
            LeaveOutEnded(snapshot, buyDate);
        }

        // The close a listing ended on is carried forward to value what is held, never to buy it.
        void LeaveOutEnded(BacktestQuarterSnapshot snapshot, DateOnly buyDate)
        {
            if (endsByListing.Count == 0)
                return;
            var ended = snapshot
                .Positions.Where(NeedsPrice)
                .Select(position => (Position: position, End: EndOf(position)))
                .Where(row => row.End?.EndedOn < buyDate);
            foreach (var (position, end) in ended)
            {
                position.Unpriced = true;
                position.ListingEnded = end.RenamedTo == null;
            }
        }

        BacktestListingEnd EndOf(BacktestPosition position)
        {
            if (!primaryTickers.TryGetValue(position.CommonStockId, out var primary))
                return null;
            var key = new ListingKey(
                position.CommonStockId,
                NormalizeTicker(position.ListedTicker ?? primary)
            );
            return endsByListing.GetValueOrDefault(key);
        }

        bool IsUnpriced(ListingKey key, DateOnly buyDate)
        {
            if (!listingByKey.TryGetValue(key, out var listing))
                return false;
            if (closesByListing.TryGetValue(key, out var closes) && closes.PriceOn(buyDate) is > 0)
                return false;
            // Bars under another symbol on or before the buy date mean the listing traded, so
            // it stays under the strict rules instead of being reported as unpriced.
            return !firstBarByListing.TryGetValue(listing.EquityListingId, out var firstBar)
                || firstBar > buyDate;
        }

        var usableFrom = ResolveUsableStart(
            snapshots,
            from,
            to,
            closesByListing,
            primaryTickers,
            benchmarkCloses,
            LeaveOutEnded,
            out var unpriced
        );
        if (usableFrom == null)
        {
            return new BacktestResult
            {
                StartDate = from,
                EndDate = to,
                Reason =
                    "no common comparable price date for the active portfolio and benchmark"
                    + (
                        unpriced == null
                            ? ""
                            : $": {unpriced} has no usable price from the start date on, so start after the holder's last filing that reports it"
                    ),
            };
        }

        if (
            !EveryRebalanceIsPriceable(
                snapshots,
                usableFrom.Value,
                to,
                closesByListing,
                primaryTickers
            )
        )
        {
            return new BacktestResult
            {
                StartDate = usableFrom.Value,
                EndDate = to,
                Reason =
                    "an in-window rebalance contains a security without a comparable exact-listing price",
            };
        }

        return HoldingsBacktestCalculator.CalculateBySeries(
            snapshots,
            usableFrom.Value,
            to,
            seriesOf: (stockId, listedTicker) =>
                primaryTickers.TryGetValue(stockId, out var primaryTicker)
                    ? closesByListing.GetValueOrDefault(
                        new ListingKey(stockId, NormalizeTicker(listedTicker ?? primaryTicker))
                    )
                    : null,
            benchmark: benchmarkCloses,
            allowPartial: allowPartial
        );
    }

    public static decimal? ForwardFill(
        Dictionary<Guid, PriceRow[]> pricesByStock,
        Guid stockId,
        DateOnly date
    ) => pricesByStock.TryGetValue(stockId, out var series) ? ForwardFill(series, date) : null;

    // Largest close on or before `date` via binary search; null when the series starts later.
    public static decimal? ForwardFill(PriceRow[] series, DateOnly date)
    {
        if (series.Length == 0)
            return null;
        var lo = 0;
        var hi = series.Length - 1;
        var matchIdx = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (series[mid].Date <= date)
            {
                matchIdx = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return matchIdx < 0 ? null : series[matchIdx].Price;
    }

    private static string NormalizeTicker(string ticker) => ticker?.Trim().ToUpperInvariant();

    private static DateOnly PriceWindowStart(DateOnly from) =>
        from > DateOnly.MinValue.AddDays(PriceLookbackDays)
            ? from.AddDays(-PriceLookbackDays)
            : DateOnly.MinValue;

    // A split up to the first loaded day leaves every close of the window on one basis.
    private IQueryable<StockSplit> SplitsInWindow(
        IReadOnlyCollection<Guid> stockIds,
        DateOnly priceWindowFrom,
        DateOnly to
    ) =>
        _splitRepository
            .GetAll()
            .Where(split =>
                stockIds.Contains(split.EquityIssuerId)
                && split.EffectiveDate > priceWindowFrom
                && split.EffectiveDate <= to
            );

    /// <summary>
    /// Whether a backtest over <paramref name="from"/>..<paramref name="to"/> would read other
    /// closes of <paramref name="stockIds"/> now than at <paramref name="calculatedAt"/>: a split
    /// inside its price window was captured or confirmed since.
    /// </summary>
    public async Task<bool> RestatedSince(
        IReadOnlyCollection<Guid> stockIds,
        DateOnly from,
        DateOnly to,
        DateTime calculatedAt,
        CancellationToken cancellationToken = default
    ) =>
        await SplitsInWindow(stockIds, PriceWindowStart(from), to)
            .AnyAsync(
                split =>
                    split.CreationTime > calculatedAt
                    || split.PriceAdjustmentAppliedTime > calculatedAt,
                cancellationToken
            );

    /// <summary>
    /// Whether the <paramref name="listedTicker"/> listing of <paramref name="stock"/> has any
    /// close a backtest over <paramref name="from"/>..<paramref name="to"/> would read.
    /// </summary>
    public async Task<bool> HasPrices(
        EquityIssuer stock,
        string listedTicker,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken = default
    )
    {
        var ticker = NormalizeTicker(listedTicker);
        var listings = await _priceRepository
            .GetUsListingReferences([stock.Id])
            .Select(listing => new { listing.Id, listing.Ticker })
            .ToListAsync(cancellationToken);
        var listingIds = listings
            .Where(listing => NormalizeTicker(listing.Ticker) == ticker)
            .Select(listing => listing.Id)
            .ToList();
        if (listingIds.Count == 0)
            return false;
        var priceWindowFrom = PriceWindowStart(from);
        return await _priceRepository
            .GetUsSeries()
            .AnyAsync(
                price =>
                    listingIds.Contains(price.EquityListingId)
                    && price.Date >= priceWindowFrom
                    && price.Date <= to,
                cancellationToken
            );
    }

    // The verified last trading day of each requested listing that has one. Keyed by the exact
    // listing: a company renamed in place keeps its listing and trades on, and a ticker another
    // company took over is another listing. Read on every run and never cached with the closes, so
    // a newly recorded end counts at once.
    private async Task<Dictionary<ListingKey, BacktestListingEnd>> LoadVerifiedEnds(
        IReadOnlyDictionary<ListingKey, ListingReference> listingByKey,
        ILookup<Guid, ListingReference> listingsByIssuer,
        IReadOnlyDictionary<Guid, string> primaryTickers,
        IReadOnlyCollection<LoadedListing> loaded,
        DateOnly to,
        CancellationToken cancellationToken
    )
    {
        var issuerIds = listingByKey.Keys.Select(key => key.CommonStockId).Distinct().ToArray();
        var evidence = await _stockRepository
            .GetDelistedListings()
            .Where(retired => issuerIds.Contains(retired.EquityIssuerId))
            .Select(retired => new
            {
                retired.EquityIssuerId,
                retired.ListedTicker,
                retired.DelistedOn,
            })
            .ToListAsync(cancellationToken);
        var evidencedOn = evidence
            .GroupBy(retired => new ListingKey(
                retired.EquityIssuerId,
                NormalizeTicker(retired.ListedTicker)
            ))
            .ToDictionary(group => group.Key, group => group.Max(retired => retired.DelistedOn));
        // The cache can hold trades after this window, read for a longer one. They refute nothing
        // here, or the same window would answer differently depending on what ran before it.
        var lastBars = loaded.ToDictionary(
            listing => listing.EquityListingId,
            listing => listing.Series.LastTradedBy(to)
        );
        var formerTickers = (
            await _stockRepository
                .GetTickerAliases()
                .Where(alias => issuerIds.Contains(alias.EquityIssuerId))
                .Select(alias => new { alias.EquityIssuerId, alias.Ticker })
                .ToListAsync(cancellationToken)
        )
            .Select(alias => new ListingKey(alias.EquityIssuerId, NormalizeTicker(alias.Ticker)))
            .ToHashSet();

        var ends = new Dictionary<ListingKey, BacktestListingEnd>();
        foreach (var (key, listing) in listingByKey)
        {
            var endedOn = VerifiedEnd(
                listing.Active,
                listing.DelistedOn,
                evidencedOn.TryGetValue(key, out var retiredOn) ? retiredOn : null,
                lastBars.GetValueOrDefault(listing.EquityListingId)
            );
            if (endedOn is { } day)
                ends[key] = new BacktestListingEnd(
                    key.ListedTicker,
                    day,
                    RenamedTo(
                        listing,
                        day,
                        listingsByIssuer[key.CommonStockId],
                        formerTickers.Contains(key)
                            ? primaryTickers.GetValueOrDefault(key.CommonStockId)
                            : null
                    )
                );
        }
        return ends;
    }

    // The ticker a retired line's company trades under when only the ticker changed: another line of
    // the same security that outlived it, or the company's main line when a rename away from this
    // ticker is on record. A product line is a security of its own and has no such successor. This
    // only words the report; prices are never joined across the two lines.
    private static string RenamedTo(
        ListingReference ended,
        DateOnly endedOn,
        IEnumerable<ListingReference> issuerListings,
        string mainTickerAfterRename
    )
    {
        var outlived = issuerListings
            .Where(line =>
                line.EquityListingId != ended.EquityListingId
                && (line.Active || line.DelistedOn > endedOn)
            )
            .OrderBy(line => line.ListedTicker, StringComparer.Ordinal)
            .ToList();
        var successor =
            outlived.Find(line => line.EquitySecurityId == ended.EquitySecurityId)
            ?? outlived.Find(line =>
                mainTickerAfterRename != null
                && !ended.WasReferenceListed
                && !line.WasReferenceListed
                && NormalizeTicker(line.ListedTicker) == NormalizeTicker(mainTickerAfterRename)
            );
        return successor?.ListedTicker;
    }

    /// <summary>
    /// When a listing verifiably ended, or null. An inactive listing without a date states no end.
    /// The retirement evidence is kept per ticker, so a listing that is active again can still
    /// carry its earlier one: a later trade refutes it. Of two dates for an inactive listing the
    /// later one counts, since the listing still traded up to it.
    /// </summary>
    internal static DateOnly? VerifiedEnd(
        bool active,
        DateOnly? delistedOn,
        DateOnly? evidencedOn,
        DateOnly? lastTradedOn
    )
    {
        if (active)
            return lastTradedOn > evidencedOn ? null : evidencedOn;
        return delistedOn > evidencedOn ? delistedOn : evidencedOn ?? delistedOn;
    }

    // Every listing is read through the process-wide series cache. A miss, or a listing whose
    // stock gained a split since its rows were read, is read for the whole window; a cached
    // listing whose tail no read covered within TailRecheckInterval is re-read from the unsettled
    // tail before its last cached date, so a newly stored or resettled close lands within that
    // interval. A corrected older close without a split waits for the window start to move or
    // for the entry's lifetime, whichever comes first.
    private async Task<List<LoadedListing>> LoadListingSeries(
        IReadOnlyDictionary<Guid, Guid> stockByListing,
        DateOnly priceWindowFrom,
        DateOnly to,
        IssuerSplitIndex splitsByIssuer,
        CancellationToken cancellationToken
    )
    {
        var loaded = new List<LoadedListing>();
        var misses = new List<Guid>();
        var hits = new List<(Guid ListingId, CachedListingSeries Series)>();
        var now = _seriesCache.UtcNow;
        foreach (var (listingId, stockId) in stockByListing)
        {
            if (
                _seriesCache.TryGet(listingId, priceWindowFrom, out var cached)
                && !RestatedSince(splitsByIssuer.For(stockId), cached.LoadedAt)
            )
            {
                if (cached.TailIsCurrent(now, to))
                    loaded.Add(new LoadedListing(listingId, stockId, cached));
                else
                    hits.Add((listingId, cached));
            }
            else
            {
                // Yesterday's generation would otherwise hold its capacity until it expires; a
                // window clamped to the first representable day has no earlier generation.
                if (priceWindowFrom > DateOnly.MinValue)
                    _seriesCache.Remove(listingId, priceWindowFrom.AddDays(-1));
                misses.Add(listingId);
            }
        }

        foreach (var batch in misses.Chunk(ListingQueryBatchSize))
        {
            var loadedAt = _seriesCache.UtcNow;
            var rows = (await QueryRows(batch, priceWindowFrom, to, cancellationToken)).ToLookup(
                row => row.EquityListingId
            );
            foreach (var listingId in batch)
            {
                var series = ToSeries(rows[listingId], loadedAt).WithTailRead(loadedAt, to);
                _seriesCache.Set(listingId, priceWindowFrom, series);
                loaded.Add(new LoadedListing(listingId, stockByListing[listingId], series));
            }
        }

        // A last date shared by a whole batch (the listings that trade daily) keeps its exact
        // tail; sparser last dates share a month, so a listing that stopped trading never widens
        // the read of the ones that trade daily and a read costs dozens of statements instead
        // of one per distinct last date.
        foreach (var bucket in TailBuckets(hits, priceWindowFrom))
        {
            foreach (var batch in bucket.Hits.Chunk(ListingQueryBatchSize))
            {
                var readAt = _seriesCache.UtcNow;
                var fresh = (
                    bucket.TailFrom <= to
                        ? await QueryRows(
                            batch.Select(hit => hit.ListingId).ToArray(),
                            bucket.TailFrom,
                            to,
                            cancellationToken
                        )
                        : []
                ).ToLookup(row => row.EquityListingId);
                foreach (var (listingId, series) in batch)
                {
                    // Stamped even when no row changed, or the next read would query the tail again.
                    var current = Replace(
                            series,
                            TailFrom(series.MaxDate, priceWindowFrom),
                            to,
                            fresh[listingId]
                        )
                        .WithTailRead(readAt, to);
                    _seriesCache.Set(listingId, priceWindowFrom, current);
                    loaded.Add(new LoadedListing(listingId, stockByListing[listingId], current));
                }
            }
        }
        return loaded;
    }

    // Hits bucketed for the tail re-read: a last date with at least a batch of listings is its
    // own bucket (it already costs a statement), the rest group by the month their series ends
    // in and are read from the earliest tail among them; Replace still trims every listing to
    // its own tail.
    internal static IEnumerable<(
        DateOnly TailFrom,
        List<(Guid ListingId, CachedListingSeries Series)> Hits
    )> TailBuckets(
        IEnumerable<(Guid ListingId, CachedListingSeries Series)> hits,
        DateOnly priceWindowFrom
    )
    {
        var byLastDate = hits.GroupBy(hit => hit.Series.MaxDate).ToList();
        foreach (var group in byLastDate.Where(group => group.Count() >= ListingQueryBatchSize))
        {
            yield return (TailFrom(group.Key, priceWindowFrom), group.ToList());
        }
        var sparse = byLastDate
            .Where(group => group.Count() < ListingQueryBatchSize)
            .SelectMany(group => group)
            .GroupBy(hit => hit.Series.MaxDate is { } last ? (last.Year, last.Month) : (0, 0));
        foreach (var group in sparse)
        {
            yield return (
                group.Min(hit => TailFrom(hit.Series.MaxDate, priceWindowFrom)),
                group.ToList()
            );
        }
    }

    // The first date a cached series is re-read from: the unsettled tail before its last row,
    // never earlier than the window itself.
    internal static DateOnly TailFrom(DateOnly? maxDate, DateOnly priceWindowFrom)
    {
        if (maxDate is not { } last)
            return priceWindowFrom;
        var tail = last.AddDays(-BacktestPriceSeriesCache.UnsettledTailDays);
        return tail < priceWindowFrom ? priceWindowFrom : tail;
    }

    private static bool RestatedSince(IEnumerable<StockSplit> issuerSplits, DateTime loadedAt) =>
        issuerSplits.Any(split =>
            split.CreationTime > loadedAt || split.PriceAdjustmentAppliedTime > loadedAt
        );

    private async Task<List<QueriedPriceRow>> QueryRows(
        IReadOnlyCollection<Guid> listingIds,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken
    ) =>
        await _priceRepository
            .GetAllSeries()
            .TagWithCallSite()
            .Where(ListingPredicate(listingIds))
            .Where(price =>
                price.Date >= from && price.Date <= to && price.Close > 0 && price.Volume > 0
            )
            .Select(price => new QueriedPriceRow(
                price.EquityListingId,
                price.SourceTicker,
                price.Date,
                price.Close
            ))
            .ToListAsync(cancellationToken);

    internal static CachedListingSeries ToSeries(
        IEnumerable<QueriedPriceRow> rows,
        DateTime loadedAt
    )
    {
        var segments = new List<CachedSeriesSegment>();
        DateOnly? maxDate = null;
        var run = new List<QueriedPriceRow>();
        foreach (var row in rows.OrderBy(row => row.Date))
        {
            if (run.Count > 0 && run[^1].SourceTicker != row.SourceTicker)
            {
                segments.Add(ToSegment(run));
                run.Clear();
            }
            run.Add(row);
            maxDate = row.Date;
        }
        if (run.Count > 0)
            segments.Add(ToSegment(run));
        return new CachedListingSeries
        {
            LoadedAt = loadedAt,
            MaxDate = maxDate,
            Segments = segments,
        };
    }

    private static CachedSeriesSegment ToSegment(List<QueriedPriceRow> run) =>
        new(
            run[0].SourceTicker,
            run.Select(row => row.Date).ToArray(),
            run.Select(row => row.Close).ToArray()
        );

    // Replaces the cached rows inside the re-read range [tailFrom, to] with the fresh ones, so a
    // bar the lane resettled is replaced, one stored since is appended and one deleted is gone;
    // rows before the tail and after a shorter read's end stay as cached. Returns the same
    // series when the range is unchanged, so an untouched tail costs no rebuild.
    internal static CachedListingSeries Replace(
        CachedListingSeries series,
        DateOnly tailFrom,
        DateOnly to,
        IEnumerable<QueriedPriceRow> fresh
    )
    {
        var cached = series
            .Segments.SelectMany(segment =>
                segment.Dates.Select(
                    (date, index) =>
                        new QueriedPriceRow(
                            Guid.Empty,
                            segment.SourceTicker,
                            date,
                            segment.Closes[index]
                        )
                )
            )
            .ToList();
        var inRange = fresh
            .Where(row => row.Date >= tailFrom && row.Date <= to)
            .Select(row => row with { EquityListingId = Guid.Empty })
            .OrderBy(row => row.Date)
            .ToList();
        if (cached.Where(row => row.Date >= tailFrom && row.Date <= to).SequenceEqual(inRange))
        {
            return series;
        }
        var kept = cached.Where(row => row.Date < tailFrom || row.Date > to);
        return ToSeries(kept.Concat(inRange), series.LoadedAt);
    }

    internal readonly record struct QueriedPriceRow(
        Guid EquityListingId,
        string SourceTicker,
        DateOnly Date,
        decimal Close
    );

    internal static Expression<Func<EquityDailyStockPrice, bool>> ListingPredicate(
        IReadOnlyCollection<Guid> listingIds
    ) => price => listingIds.Contains(price.EquityListingId);

    // A listing's series can start late, and a first usable close can land after a weekend or
    // holiday. Advance until the benchmark and every security in the then-active snapshot can
    // be priced; repeat when that advance crosses a later rebalance.
    private static DateOnly? ResolveUsableStart(
        IReadOnlyList<BacktestQuarterSnapshot> snapshots,
        DateOnly requestedFrom,
        DateOnly to,
        IReadOnlyDictionary<ListingKey, BacktestListingCloses> closesByListing,
        IReadOnlyDictionary<Guid, string> primaryTickers,
        BacktestListingCloses benchmarkCloses,
        Action<BacktestQuarterSnapshot, DateOnly> leaveOutEnded,
        out string unpriced
    )
    {
        // The first holding whose series has no usable price from the start on; it names what blocks the run.
        unpriced = null;
        if (snapshots.Count == 0)
            return requestedFrom;

        var ordered = snapshots
            .Select(snapshot =>
                (
                    Snapshot: snapshot,
                    RebalanceDate: HoldingsBacktestCalculator.RebalanceDateOf(snapshot.ReportDate)
                )
            )
            .OrderBy(entry => entry.RebalanceDate)
            .ToList();
        var candidate = requestedFrom;

        // Each pass either stabilizes or advances across at least one first-price/rebalance date.
        // The extra two passes cover the initial benchmark and requested-start adjustments.
        var maxPasses = ordered.Count + closesByListing.Count + 2;
        for (var pass = 0; pass < maxPasses; pass++)
        {
            var priorIndex = ordered.FindLastIndex(entry => entry.RebalanceDate <= candidate);
            var snapshotIndex = priorIndex < 0 ? 0 : priorIndex;
            var active = ordered[snapshotIndex];
            var start = active.RebalanceDate > candidate ? active.RebalanceDate : candidate;
            if (start > to)
                return candidate;

            // The first portfolio is bought on the start itself, which can move past a listing's end.
            leaveOutEnded(active.Snapshot, start);

            var next = FirstUsableDate(benchmarkCloses, start);
            if (next == null)
                return null;

            // Every reported holding is left out: start at the next rebalance rather than sit
            // in cash and publish a flat stretch as the manager's return.
            if (
                !active.Snapshot.Positions.Any(position => position.IsCloneable)
                && active.Snapshot.Positions.FirstOrDefault(position => position.Unpriced)
                    is { } leftOut
            )
            {
                if (
                    snapshotIndex + 1 >= ordered.Count
                    || ordered[snapshotIndex + 1].RebalanceDate > to
                )
                {
                    unpriced = NormalizeTicker(
                        leftOut.ListedTicker
                            ?? primaryTickers.GetValueOrDefault(leftOut.CommonStockId)
                    );
                    return null;
                }
                candidate = ordered[snapshotIndex + 1].RebalanceDate;
                continue;
            }

            foreach (
                var position in active.Snapshot.Positions.Where(position => position.IsCloneable)
            )
            {
                if (!primaryTickers.TryGetValue(position.CommonStockId, out var primaryTicker))
                {
                    unpriced = position.ListedTicker;
                    return null;
                }

                var key = new ListingKey(
                    position.CommonStockId,
                    NormalizeTicker(position.ListedTicker ?? primaryTicker)
                );
                if (
                    !closesByListing.TryGetValue(key, out var closes)
                    || FirstUsableDate(closes, start) is not { } firstPriceDate
                )
                {
                    unpriced = key.ListedTicker;
                    return null;
                }

                if (firstPriceDate > next.Value)
                    next = firstPriceDate;
            }

            if (next.Value == start)
                return start;
            if (next.Value > to)
                return null;

            candidate = next.Value;
        }

        return null;
    }

    private static DateOnly? FirstUsableDate(BacktestListingCloses closes, DateOnly date) =>
        closes.PriceOn(date) is > 0 ? date : closes.FirstPricedAfter(date);

    // A cloneable position without a close on its rebalance date (an ambiguous symbol, or bars
    // stored under another symbol) would silently lose its weight and publish a false loss, and a
    // quarter with nothing to buy would publish cash. Fail the result before simulation instead.
    private static bool EveryRebalanceIsPriceable(
        IReadOnlyList<BacktestQuarterSnapshot> snapshots,
        DateOnly from,
        DateOnly to,
        IReadOnlyDictionary<ListingKey, BacktestListingCloses> closesByListing,
        IReadOnlyDictionary<Guid, string> primaryTickers
    )
    {
        foreach (var snapshot in snapshots)
        {
            var rebalanceDate = HoldingsBacktestCalculator.RebalanceDateOf(snapshot.ReportDate);
            if (rebalanceDate < from || rebalanceDate > to)
                continue;

            // Every holding left out: the clone would sit in cash for the quarter and the flat
            // stretch would be scored as the manager's return, so the result is unavailable.
            if (
                snapshot.Positions.Any(position => position.Unpriced)
                && !snapshot.Positions.Any(position => position.IsCloneable)
            )
                return false;

            foreach (var position in snapshot.Positions.Where(position => position.IsCloneable))
            {
                if (!primaryTickers.TryGetValue(position.CommonStockId, out var primaryTicker))
                    return false;

                var key = new ListingKey(
                    position.CommonStockId,
                    NormalizeTicker(position.ListedTicker ?? primaryTicker)
                );
                if (
                    !closesByListing.TryGetValue(key, out var closes)
                    || closes.PriceOn(rebalanceDate) is not > 0
                )
                {
                    return false;
                }
            }
        }

        return true;
    }

    private readonly record struct RequestedListing(Guid CommonStockId, string ListedTicker);

    internal readonly record struct ListingKey(Guid CommonStockId, string ListedTicker);

    private sealed record ListingReference(
        Guid CommonStockId,
        string ListedTicker,
        Guid EquityListingId,
        Guid EquitySecurityId,
        bool Active,
        DateOnly? DelistedOn,
        bool WasReferenceListed
    );

    private readonly record struct LoadedListing(
        Guid EquityListingId,
        Guid CommonStockId,
        CachedListingSeries Series
    );

    public readonly record struct PriceRow(Guid StockId, DateOnly Date, decimal Price);
}
