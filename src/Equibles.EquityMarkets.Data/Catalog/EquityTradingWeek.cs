namespace Equibles.EquityMarkets.Data.Catalog;

public enum EquityTradingWeek
{
    MondayToFriday,
    SundayToThursday,
}

// Changes take effect on the stated local date.
public sealed record EquityTradingWeekChange(DateOnly EffectiveFrom, EquityTradingWeek Week);

public static class EquityTradingWeekExtensions
{
    public static bool Includes(this EquityTradingWeek week, DayOfWeek day)
    {
        // These weeks stay within one DayOfWeek range. A Saudi history before 2013 will need Saturday through Wednesday.
        var (first, last) = week switch
        {
            EquityTradingWeek.MondayToFriday => (DayOfWeek.Monday, DayOfWeek.Friday),
            EquityTradingWeek.SundayToThursday => (DayOfWeek.Sunday, DayOfWeek.Thursday),
            _ => throw new ArgumentOutOfRangeException(nameof(week)),
        };
        return day >= first && day <= last;
    }
}
