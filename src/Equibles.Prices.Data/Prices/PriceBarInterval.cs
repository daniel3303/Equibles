using System.Globalization;
using Equibles.Prices.Data.Models;

namespace Equibles.Prices.Data.Prices;

public enum PriceBarInterval
{
    Daily,
    Weekly,
    Monthly,
}

// One aggregated bar: labelled by its last traded session, and Partial when the requested window
// cuts its period, the period is still trading or its last weekday's row may still be on its way,
// so an open week or month never reads as settled.
// AdjustedClose is null where the listing's AdjustedCloseBoundary withholds it.
public sealed record PriceBar(
    DateOnly Date,
    DateOnly PeriodStart,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal? AdjustedClose,
    long Volume,
    bool Partial
);

// Rolls daily bars into ISO weeks or calendar months: the first open, the highest high, the lowest
// low, the last close and adjusted close, and the summed volume. Raw rows carry no split basis, so
// a bucket inherits whatever basis its daily rows have.
public static class PriceBarAggregation
{
    public static bool TryParse(string value, out PriceBarInterval interval)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "" or "daily" or "day" or "1d":
                interval = PriceBarInterval.Daily;
                return true;
            case "weekly" or "week" or "1wk":
                interval = PriceBarInterval.Weekly;
                return true;
            case "monthly" or "month" or "1mo":
                interval = PriceBarInterval.Monthly;
                return true;
            default:
                interval = PriceBarInterval.Daily;
                return false;
        }
    }

    // How long a period whose last weekday has no row stays Partial after that day. Daily rows can
    // land days after their session; past this, the day reads as a holiday or one without trades.
    private const int LateRowGraceDays = 3;

    // Bars oldest first. The window is the requested [start, end] after any release hold, so a
    // bucket the window starts or ends inside is marked Partial. So is one whose last weekday is
    // today or later: a window reaching the period's end (a default end of today, or a future
    // endDate) does not mean its sessions have traded. So is one whose last weekday may still be
    // waiting for its row; a row from that day or later, in any bucket, settles it at once.
    // With a boundary, a bucket's adjusted close is null where its last session's is unusable;
    // without one the stored value passes through as it is.
    public static List<PriceBar> Aggregate(
        IEnumerable<EquityDailyStockPrice> dailyBars,
        PriceBarInterval interval,
        DateOnly start,
        DateOnly end,
        DateOnly today,
        AdjustedCloseBoundary? adjustedCloses = null
    )
    {
        var ordered = dailyBars.OrderBy(bar => bar.Date).ToList();
        if (ordered.Count == 0)
            return [];

        var newest = ordered[^1].Date;
        return ordered
            .GroupBy(bar => PeriodStart(bar.Date, interval))
            .Select(bucket =>
            {
                var bars = bucket.ToList();
                var periodStart = bucket.Key;
                var periodEnd = PeriodEnd(periodStart, interval);
                var lastWeekday = LastWeekday(periodStart, periodEnd);
                return new PriceBar(
                    bars[^1].Date,
                    periodStart,
                    bars[0].Open,
                    bars.Max(bar => bar.High),
                    bars.Min(bar => bar.Low),
                    bars[^1].Close,
                    adjustedCloses is { } boundary ? boundary.Of(bars[^1]) : bars[^1].AdjustedClose,
                    bars.Sum(bar => bar.Volume),
                    start > FirstWeekday(periodStart, periodEnd)
                        || end < lastWeekday
                        || lastWeekday >= today
                        || (newest < lastWeekday && today <= lastWeekday.AddDays(LateRowGraceDays))
                );
            })
            .ToList();
    }

    public static DateOnly PeriodStart(DateOnly date, PriceBarInterval interval) =>
        interval switch
        {
            PriceBarInterval.Weekly => DateOnly.FromDateTime(
                ISOWeek.ToDateTime(
                    ISOWeek.GetYear(date.ToDateTime(TimeOnly.MinValue)),
                    ISOWeek.GetWeekOfYear(date.ToDateTime(TimeOnly.MinValue)),
                    DayOfWeek.Monday
                )
            ),
            PriceBarInterval.Monthly => new DateOnly(date.Year, date.Month, 1),
            _ => date,
        };

    private static DateOnly PeriodEnd(DateOnly periodStart, PriceBarInterval interval) =>
        interval switch
        {
            PriceBarInterval.Weekly => periodStart.AddDays(6),
            PriceBarInterval.Monthly => periodStart.AddMonths(1).AddDays(-1),
            _ => periodStart,
        };

    // A window that starts on the weekend before the period's first weekday, or ends on the weekend
    // after its last one, still covers every session of the period.
    private static DateOnly FirstWeekday(DateOnly periodStart, DateOnly periodEnd)
    {
        var day = periodStart;
        while (day < periodEnd && IsWeekend(day))
            day = day.AddDays(1);
        return day;
    }

    private static DateOnly LastWeekday(DateOnly periodStart, DateOnly periodEnd)
    {
        var day = periodEnd;
        while (day > periodStart && IsWeekend(day))
            day = day.AddDays(-1);
        return day;
    }

    private static bool IsWeekend(DateOnly day) =>
        day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
}
