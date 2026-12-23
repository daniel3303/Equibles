namespace Equibles.Fred.HostedService.UsSchedules;

public readonly record struct ScheduleRange(DateOnly From, DateOnly To)
{
    public bool Contains(DateOnly date) => date >= From && date <= To;

    public static ScheduleRange Months(DateOnly first, DateOnly last) =>
        new(new DateOnly(first.Year, first.Month, 1), MonthEnd(last));

    public static DateOnly MonthEnd(DateOnly date) =>
        new(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month));
}
