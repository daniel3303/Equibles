using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// One listing's closes as a single backtest reads them, straight from the cached arrays. It
/// remembers the position it last answered from, so it belongs to one run and is never stored
/// or shared.
/// </summary>
internal sealed class BacktestListingCloses : IBacktestPriceSeries
{
    private readonly DateOnly[] _dates;
    private readonly decimal[] _closes;
    private readonly int _count;
    private readonly BacktestBlockingSplit[] _splits;
    private int _position = -1;

    private BacktestListingCloses(
        DateOnly[] dates,
        decimal[] closes,
        int count,
        BacktestBlockingSplit[] splits,
        BacktestListingEnd end
    )
    {
        _dates = dates;
        _closes = closes;
        _count = count;
        _splits = splits;
        ListingEnd = end;
    }

    public BacktestListingEnd ListingEnd { get; }

    /// <summary>
    /// The closes <paramref name="segments"/> state up to <paramref name="to"/>, or null when they
    /// state none. The cache can hold later ones for a request with a later end.
    /// <paramref name="splits"/> are the listing's uncertified ones. After its verified
    /// <paramref name="end"/> the ticker can carry another security's closes, so none is read.
    /// </summary>
    public static BacktestListingCloses Create(
        IReadOnlyList<CachedSeriesSegment> segments,
        DateOnly to,
        BacktestBlockingSplit[] splits,
        BacktestListingEnd end = null
    )
    {
        if (end?.EndedOn < to)
            to = end.EndedOn;
        var (dates, closes) =
            segments.Count == 1 ? (segments[0].Dates, segments[0].Closes) : Merge(segments);
        var count = LastOnOrBefore(dates, dates.Length, to) + 1;
        return count == 0 ? null : new BacktestListingCloses(dates, closes, count, splits, end);
    }

    public decimal? PriceOn(DateOnly date)
    {
        var index = IndexOn(date);
        return index < 0 ? null : _closes[index];
    }

    public DateOnly? CloseDateOn(DateOnly date)
    {
        var index = IndexOn(date);
        return index < 0 ? null : _dates[index];
    }

    public IEnumerable<BacktestBlockingSplit> UncertifiedSplits(DateOnly from, DateOnly to)
    {
        if (_splits.Length == 0)
            return [];
        var close = CloseDateOn(from);
        return _splits.Where(split =>
            (close == null || split.EffectiveDate > close) && split.EffectiveDate <= to
        );
    }

    /// <summary>The first day after <paramref name="date"/> with a close above zero.</summary>
    public DateOnly? FirstPricedAfter(DateOnly date)
    {
        for (var index = LastOnOrBefore(_dates, _count, date) + 1; index < _count; index++)
        {
            if (_closes[index] > 0)
                return _dates[index];
        }
        return null;
    }

    // A listing that left a symbol and came back, or two listings of one issuer that carried it,
    // give several segments under that symbol. Where two state the same day the later one counts.
    private static (DateOnly[] Dates, decimal[] Closes) Merge(
        IReadOnlyList<CachedSeriesSegment> segments
    )
    {
        var rows = segments
            .SelectMany(segment =>
                segment.Dates.Select((date, index) => (Date: date, Close: segment.Closes[index]))
            )
            .OrderBy(row => row.Date)
            .ToList();
        return (rows.Select(row => row.Date).ToArray(), rows.Select(row => row.Close).ToArray());
    }

    // The simulation asks day after day, so the answer is nearly always the last position or the
    // one after it; any other date, an earlier one included, is searched.
    private int IndexOn(DateOnly date)
    {
        if (_position >= 0 && _dates[_position] <= date)
        {
            if (_position + 1 == _count || _dates[_position + 1] > date)
                return _position;
            if (_position + 2 == _count || _dates[_position + 2] > date)
                return ++_position;
        }

        var index = LastOnOrBefore(_dates, _count, date);
        if (index >= 0)
            _position = index;
        return index;
    }

    // The last of the first `count` dates that is on or before `date`, or -1. Array.BinarySearch
    // may answer with either of two equal dates; the last one is the close that counts.
    private static int LastOnOrBefore(DateOnly[] dates, int count, DateOnly date)
    {
        var low = 0;
        var high = count;
        while (low < high)
        {
            var middle = (low + high) >>> 1;
            if (dates[middle] <= date)
                low = middle + 1;
            else
                high = middle;
        }
        return low - 1;
    }
}
