using Equibles.Core.AutoWiring;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// Process-wide exact-listing close series for the clone backtests. Clone cards, the multi-filer
/// page, the smart-money index and fund scoring read the same three-year windows for the same
/// few thousand listings, so each listing's rows are read once per window start and extended
/// with a bounded delta query instead of being re-read for every holder.
/// </summary>
[Service(ServiceLifetime.Singleton)]
public sealed class BacktestPriceSeriesCache : IDisposable
{
    // Rows, not bytes: about 20 bytes per row keeps the whole US universe over three years
    // (roughly seven million rows) resident with headroom.
    public const long DefaultRowCapacity = 12_000_000;

    // Counted from the full read, never from the last delta, so a daily reader still re-reads
    // the whole window within this bound; the window start usually moves sooner.
    public static readonly TimeSpan EntryLifetime = TimeSpan.FromHours(36);

    // The price lane resettles a bar's OHLC and volume for VolumeResettleWindowDays after it is
    // first stored (15 on production), so a read re-reads this tail unless another read did so
    // within TailRecheckInterval.
    public const int UnsettledTailDays = 20;

    // One tail read serves every backtest of that listing for this long, so a scoring cycle over
    // thousands of overlapping portfolios reads each tail once instead of once per filer. It is the
    // clone card's own cache duration, so a card's newest close lags by at most two of them.
    public static readonly TimeSpan TailRecheckInterval = TimeSpan.FromMinutes(10);

    private readonly MemoryCache _cache;
    private readonly TimeProvider _timeProvider;

    public BacktestPriceSeriesCache(TimeProvider timeProvider = null)
        : this(DefaultRowCapacity, timeProvider) { }

    internal BacktestPriceSeriesCache(long rowCapacity, TimeProvider timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = rowCapacity });
    }

    public DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    public bool TryGet(Guid listingId, DateOnly windowFrom, out CachedListingSeries series) =>
        _cache.TryGetValue((listingId, windowFrom), out series);

    public void Set(Guid listingId, DateOnly windowFrom, CachedListingSeries series) =>
        _cache.Set(
            (listingId, windowFrom),
            series,
            new MemoryCacheEntryOptions
            {
                Size = Math.Max(1, series.RowCount),
                AbsoluteExpiration =
                    new DateTimeOffset(series.LoadedAt, TimeSpan.Zero) + EntryLifetime,
            }
        );

    public void Remove(Guid listingId, DateOnly windowFrom) =>
        _cache.Remove((listingId, windowFrom));

    public void Dispose() => _cache.Dispose();
}

/// <summary>
/// One listing's cached rows: traded closes above zero, ascending by date, split into runs of
/// the symbol each row was stored under, so the loader matches a holding's symbol run by run.
/// </summary>
public sealed class CachedListingSeries
{
    /// <summary>When the full window was read; a split captured or applied later evicts it.</summary>
    public required DateTime LoadedAt { get; init; }

    /// <summary>Oldest cached date, or null when the window held no rows.</summary>
    public DateOnly? FirstDate => Segments.Count == 0 ? null : Segments[0].Dates[0];

    /// <summary>Newest cached date, or null when the window held no rows.</summary>
    public required DateOnly? MaxDate { get; init; }

    public required IReadOnlyList<CachedSeriesSegment> Segments { get; init; }

    /// <summary>When the unsettled tail was last read; the default is never, so it is re-read.</summary>
    public DateTime TailReadAt { get; init; }

    /// <summary>The last date that tail read covered; a later requested end re-reads it.</summary>
    public DateOnly TailReadThrough { get; init; }

    /// <summary>Newest cached date up to <paramref name="date"/>, or null when there is none.</summary>
    public DateOnly? LastTradedBy(DateOnly date) =>
        MaxDate <= date
            ? MaxDate
            : Segments
                .SelectMany(segment => segment.Dates)
                .Where(traded => traded <= date)
                .Select(traded => (DateOnly?)traded)
                .Max();

    public int RowCount => Segments.Sum(segment => segment.Dates.Length);

    public bool TailIsCurrent(DateTime now, DateOnly to) =>
        TailReadThrough >= to && now - TailReadAt < BacktestPriceSeriesCache.TailRecheckInterval;

    public CachedListingSeries WithTailRead(DateTime readAt, DateOnly through) =>
        new()
        {
            LoadedAt = LoadedAt,
            MaxDate = MaxDate,
            Segments = Segments,
            TailReadAt = readAt,
            TailReadThrough = through,
        };
}

/// <summary>
/// One symbol's run of closes. Backtests read these arrays in place while other requests replace
/// the cache entry, so nothing ever writes into them: a changed run is a new segment.
/// </summary>
public sealed record CachedSeriesSegment(string SourceTicker, DateOnly[] Dates, decimal[] Closes);
