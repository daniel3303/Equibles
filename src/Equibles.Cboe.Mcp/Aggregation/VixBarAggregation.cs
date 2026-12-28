using System.Globalization;
using Equibles.Cboe.Data.Models;

namespace Equibles.Cboe.Mcp.Aggregation;

// Rolls daily VIX candles into ISO weeks or calendar months: the first open, the highest high,
// the lowest low and the last close. Mirrors PriceBarAggregation for stock prices, without
// volume or an adjusted close, which an index level does not have.
public static class VixBarAggregation
{
    public static bool TryParse(string value, out VixBarInterval interval)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "" or "daily" or "day" or "1d":
                interval = VixBarInterval.Daily;
                return true;
            case "weekly" or "week" or "1wk":
                interval = VixBarInterval.Weekly;
                return true;
            case "monthly" or "month" or "1mo":
                interval = VixBarInterval.Monthly;
                return true;
            default:
                interval = VixBarInterval.Daily;
                return false;
        }
    }

    // Bars oldest first. The window is the requested [start, end], so a bucket the window starts
    // or ends inside is marked Partial. So is one whose last weekday is after latestStored, the
    // newest session stored for the whole series: a session's row lands about a day after it
    // trades, so a period can read as finished before its last session is stored. A period that
    // ends on a holiday settles once the next session is stored.
    public static List<VixBar> Aggregate(
        IEnumerable<CboeVixDaily> daily,
        VixBarInterval interval,
        DateOnly start,
        DateOnly end,
        DateOnly latestStored
    ) =>
        daily
            .OrderBy(day => day.Date)
            .GroupBy(day => PeriodStart(day.Date, interval))
            .Select(bucket =>
            {
                var days = bucket.ToList();
                var periodStart = bucket.Key;
                var periodEnd = PeriodEnd(periodStart, interval);
                return new VixBar(
                    days[^1].Date,
                    periodStart,
                    days[0].Open,
                    days.Max(day => day.High),
                    days.Min(day => day.Low),
                    days[^1].Close,
                    start > FirstWeekday(periodStart, periodEnd)
                        || end < LastWeekday(periodStart, periodEnd)
                        || LastWeekday(periodStart, periodEnd) > latestStored
                );
            })
            .ToList();

    public static DateOnly PeriodStart(DateOnly date, VixBarInterval interval) =>
        interval switch
        {
            VixBarInterval.Weekly => DateOnly.FromDateTime(
                ISOWeek.ToDateTime(
                    ISOWeek.GetYear(date.ToDateTime(TimeOnly.MinValue)),
                    ISOWeek.GetWeekOfYear(date.ToDateTime(TimeOnly.MinValue)),
                    DayOfWeek.Monday
                )
            ),
            VixBarInterval.Monthly => new DateOnly(date.Year, date.Month, 1),
            _ => date,
        };

    private static DateOnly PeriodEnd(DateOnly periodStart, VixBarInterval interval) =>
        interval switch
        {
            VixBarInterval.Weekly => periodStart.AddDays(6),
            VixBarInterval.Monthly => periodStart.AddMonths(1).AddDays(-1),
            _ => periodStart,
        };

    // A window that starts on the weekend before the period's first weekday, or ends on the
    // weekend after its last one, still covers every session of the period.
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
