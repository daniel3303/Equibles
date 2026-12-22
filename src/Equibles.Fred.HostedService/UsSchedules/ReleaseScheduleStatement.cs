namespace Equibles.Fred.HostedService.UsSchedules;

/// <summary>
/// What one publisher states about one release: its dates, and the ranges it speaks for. Inside a
/// range a day it does not list is a day without a release; outside them it says nothing. Ranges
/// are whole months, so the first or last date of a schedule can move without leaving its old day
/// behind.
/// </summary>
public sealed record ReleaseScheduleStatement(
    IReadOnlySet<DateOnly> Dates,
    IReadOnlyList<ScheduleRange> Ranges
)
{
    /// <summary>A list that runs without a gap from its first month to its last.</summary>
    public static ReleaseScheduleStatement Spanning(IReadOnlyCollection<DateOnly> dates) =>
        new(dates.ToHashSet(), [ScheduleRange.Months(dates.Min(), dates.Max())]);

    /// <summary>
    /// A list kept month by month, where a month without an entry was left out rather than stated
    /// as empty.
    /// </summary>
    public static ReleaseScheduleStatement ByMonth(IReadOnlyCollection<DateOnly> dates) =>
        new(
            dates.ToHashSet(),
            dates.Select(date => ScheduleRange.Months(date, date)).Distinct().ToList()
        );

    public bool Covers(DateOnly date) => Ranges.Any(range => range.Contains(date));
}
