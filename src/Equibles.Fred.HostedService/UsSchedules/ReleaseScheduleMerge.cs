namespace Equibles.Fred.HostedService.UsSchedules;

public static class ReleaseScheduleMerge
{
    /// <summary>
    /// One release's schedule from several publishers, the most authoritative first. Each speaks
    /// only for its own ranges, and a lower one is heard only outside those of the ones above it.
    /// </summary>
    public static ReleaseScheduleStatement Merge(IEnumerable<ReleaseScheduleStatement> byPrecedence)
    {
        var dates = new HashSet<DateOnly>();
        var ranges = new List<ScheduleRange>();
        foreach (var statement in byPrecedence)
        {
            dates.UnionWith(
                statement.Dates.Where(date => !ranges.Any(range => range.Contains(date)))
            );
            ranges.AddRange(statement.Ranges);
        }
        return new(dates, ranges);
    }
}
