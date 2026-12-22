using System.Globalization;
using Equibles.Fred.HostedService.UsSchedules;
using Equibles.Integrations.Fred.Models;

namespace Equibles.Fred.HostedService.Services;

/// <summary>What FRED's calendar answered for one release.</summary>
public sealed record FredReleaseListing
{
    /// <summary>The dates it lists; none for a carried-forward release, whose days are fills.</summary>
    public IReadOnlySet<DateOnly> Dates { get; private init; } = new HashSet<DateOnly>();

    /// <summary>Null when FRED listed nothing: it then says nothing about the release.</summary>
    public ReleaseScheduleStatement Statement { get; private init; }

    public bool IsCarriedForward { get; private init; }

    public bool WasRead { get; private init; }

    public static readonly FredReleaseListing Unread = new();

    public static FredReleaseListing Read(
        IEnumerable<FredReleaseDateRecord> records,
        DateOnly windowStart
    )
    {
        var listed = new HashSet<DateOnly>();
        foreach (var record in records)
        {
            if (
                DateOnly.TryParse(
                    record.Date,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var date
                )
            )
                listed.Add(date);
        }
        if (listed.Count == 0)
            return new() { WasRead = true };

        // FRED fills a "release date" for every calendar day of a release backed by a daily level
        // it carries forward (the FOMC Press Release, through the target range). Those days are no
        // announcements, so they are not dates of the calendar. A whole weekend tells a fill: a
        // single Saturday or Sunday may be a real date, and must not cost a release its schedule.
        var carriedForward = listed.Any(date =>
            date.DayOfWeek == DayOfWeek.Saturday && listed.Contains(date.AddDays(1))
        );
        var dates = carriedForward ? [] : listed;
        // FRED was asked from the window's start, so it speaks from there.
        var range = new ScheduleRange(windowStart, ScheduleRange.MonthEnd(listed.Max()));
        return new()
        {
            Dates = dates,
            Statement = new(dates, [range]),
            IsCarriedForward = carriedForward,
            WasRead = true,
        };
    }
}
