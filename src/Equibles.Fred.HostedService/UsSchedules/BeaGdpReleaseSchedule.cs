using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.Core.Calendars;
using Equibles.Fred.Data.Models;

namespace Equibles.Fred.HostedService.UsSchedules;

// The calendar subscription supplies dated GDP titles, including the first print called
// "Initial Estimate" after the 2025 shutdown. The separate JSON feed only supplies dates.
internal static partial class BeaGdpReleaseSchedule
{
    internal const int ReleaseId = 53;
    internal const string Address =
        "https://www.bea.gov/news/schedule/ics/online-calendar-subscription.ics";

    private static readonly string[] Quarters = ["first", "second", "third", "fourth"];

    internal static string ReferencePeriod(DateOnly period) =>
        FormattableString.Invariant($"{Quarters[(period.Month - 1) / 3]} quarter {period.Year}");

    internal static IReadOnlyDictionary<DateOnly, BeaGdpRelease> Parse(string body)
    {
        // iCalendar continuation lines begin with a space or tab. DTSTART is a UTC instant;
        // SUMMARY is an escaped text value.
        var calendar = FoldedLine().Replace(body.Trim(), "");
        if (
            !calendar.StartsWith("BEGIN:VCALENDAR\n", StringComparison.Ordinal)
                && !calendar.StartsWith("BEGIN:VCALENDAR\r\n", StringComparison.Ordinal)
            || !calendar.EndsWith("END:VCALENDAR", StringComparison.Ordinal)
        )
            throw new InvalidDataException("The BEA GDP schedule is not an iCalendar document.");

        var results = new Dictionary<DateOnly, BeaGdpRelease>();
        var estimates = CalendarEvent()
            .Matches(calendar)
            .Select(entry =>
            {
                var summary = Summary()
                    .Match(entry.Value)
                    .Groups["title"]
                    .Value.Replace(@"\,", ",");
                return (Event: entry.Value, Title: GdpTitle().Match(summary));
            })
            .Where(estimate => estimate.Title.Success);
        foreach (var (entry, title) in estimates)
        {
            var start = StartTime().Match(entry).Groups["instant"].Value;
            if (
                !DateTimeOffset.TryParseExact(
                    start,
                    "yyyyMMdd'T'HHmmss'Z'",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var instant
                )
            )
                throw new InvalidDataException(
                    "A dated GDP estimate has no UTC start in the BEA schedule."
                );

            var date = UsMarketCalendar.EasternDate(instant);
            var ordinal = title.Groups["ordinal"].Value[0] - '1';
            var year = int.Parse(title.Groups["year"].Value, CultureInfo.InvariantCulture);
            var stage = title.Groups["stage"].Value.ToLowerInvariant() switch
            {
                "advance" or "initial" => FredReleaseDate.AdvanceStage,
                var stated => stated,
            };
            var item = new BeaGdpRelease(
                ReferencePeriod(new DateOnly(year, ordinal * 3 + 1, 1)),
                stage
            );
            if (!results.TryAdd(date, item) && results[date] != item)
                throw new InvalidDataException(
                    $"The BEA schedule gives conflicting GDP estimates on {date:yyyy-MM-dd}."
                );
        }

        return results;
    }

    [GeneratedRegex(@"\r?\n[ \t]")]
    private static partial Regex FoldedLine();

    [GeneratedRegex(
        @"^BEGIN:VEVENT\r?\n.*?^END:VEVENT\r?$",
        RegexOptions.Multiline | RegexOptions.Singleline
    )]
    private static partial Regex CalendarEvent();

    [GeneratedRegex(@"^SUMMARY:(?<title>[^\r\n]+)", RegexOptions.Multiline)]
    private static partial Regex Summary();

    [GeneratedRegex(@"^DTSTART(?:;VALUE=DATE-TIME)?:(?<instant>[^\r\n]+)", RegexOptions.Multiline)]
    private static partial Regex StartTime();

    [GeneratedRegex(
        @"^(?:Gross Domestic Product, (?<ordinal>1st|2nd|3rd|4th) Quarter(?: and Year)? (?<year>[12][0-9]{3}) \((?<stage>Advance|Initial|Second|Third|Updated) Estimate\)|(?:GDP|Gross Domestic Product) \((?<stage>Advance|Initial|Second|Third|Updated) Estimate\)[^;]*?, (?<ordinal>1st|2nd|3rd|4th) Quarter(?: and Year)? (?<year>[12][0-9]{3})(?:[;,]|$))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex GdpTitle();
}
