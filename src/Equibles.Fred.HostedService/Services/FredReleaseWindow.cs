using Equibles.Core.Calendars;

namespace Equibles.Fred.HostedService.Services;

/// <summary>
/// When on a release day the release checks run. FRED's calendar gives dates but no times; the
/// High and Medium US prints land between 08:30 and 16:30 Eastern and reach FRED within about
/// half an hour, so one Eastern window spans them all, in standard and daylight time alike.
/// </summary>
public static class FredReleaseWindow
{
    public static readonly TimeOnly Opens = new(8, 25);
    public static readonly TimeOnly Closes = new(18, 0);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(2);

    public static DateTimeOffset OpensAt(DateOnly releaseDay) => EasternInstant(releaseDay, Opens);

    public static DateTimeOffset ClosesAt(DateOnly releaseDay) =>
        EasternInstant(releaseDay, Closes);

    /// <summary>
    /// The first instant at or after <paramref name="earliest"/> inside the window of one of
    /// <paramref name="releaseDays"/>; null when none of them has any of its window left.
    /// </summary>
    public static DateTimeOffset? NextCheck(
        DateTimeOffset earliest,
        IEnumerable<DateOnly> releaseDays
    ) =>
        releaseDays
            .Order()
            .Select(day => (Opens: OpensAt(day), Closes: ClosesAt(day)))
            .Where(window => earliest < window.Closes)
            .Select(window => (DateTimeOffset?)(earliest < window.Opens ? window.Opens : earliest))
            .FirstOrDefault();

    private static DateTimeOffset EasternInstant(DateOnly day, TimeOnly time) =>
        new(
            TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(time), UsMarketCalendar.EasternTimeZone),
            TimeSpan.Zero
        );
}
