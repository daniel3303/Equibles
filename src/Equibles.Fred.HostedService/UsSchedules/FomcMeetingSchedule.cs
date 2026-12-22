using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Equibles.Fred.HostedService.UsSchedules;

/// <summary>
/// The Federal Open Market Committee's meeting calendar, one panel per year. A decision is
/// published on a meeting's last day, so that day alone is a date of FRED's FOMC Press Release.
/// </summary>
public partial class FomcMeetingSchedule : IUsReleaseSchedule
{
    private const int PressRelease = 101;

    // The Federal Reserve Act has the Committee meet at least four times a year, so a year with
    // fewer was not read whole.
    private const int FewestMeetings = 4;

    public string Publisher => "Federal Open Market Committee";

    public string Address => "https://www.federalreserve.gov/monetarypolicy/fomccalendars.htm";

    public IReadOnlyCollection<int> ReleaseIds { get; } = [PressRelease];

    public UsScheduleReading Parse(string body)
    {
        var decisions = new HashSet<DateOnly>();
        var years = new List<ScheduleRange>();
        var others = 0;
        foreach (Match panel in YearPanel().Matches(Comment().Replace(body, "")))
        {
            var year = int.Parse(panel.Groups["year"].Value, CultureInfo.InvariantCulture);
            var rows = MeetingRow().Split(panel.Groups["rows"].Value).Skip(1).ToList();
            var decided = rows.Select(row => DecisionDay(year, row))
                .Where(day => day.HasValue)
                .Select(day => day.Value)
                .ToHashSet();
            if (decided.Count < FewestMeetings)
                throw new InvalidDataException(
                    $"The Committee's calendar lists {decided.Count} decisions in {year}."
                );
            decisions.UnionWith(decided);
            years.Add(new(new DateOnly(year, 1, 1), new DateOnly(year, 12, 31)));
            others += rows.Count - decided.Count;
        }
        if (years.Count == 0)
            throw new InvalidDataException("The Committee's page holds no meeting calendar.");
        return new(
            new Dictionary<int, ReleaseScheduleStatement>
            {
                [PressRelease] = new(decisions, years),
            },
            others
        );
    }

    // Null for an entry the Committee marks as something else than a decision: a note beside the
    // days ("notation vote"), or a meeting of another kind (the strategy meeting of October 2027).
    // A held meeting carries its statement and an upcoming one carries nothing; any other wording
    // is refused, since taking it either way could show a wrong day or drop a right one.
    private static DateOnly? DecisionDay(int year, string row)
    {
        var cells = MeetingCells().Match(row);
        if (!cells.Success)
            throw new InvalidDataException(
                $"The Committee's calendar holds a meeting of {year} without its month or days."
            );
        var days = Text(cells.Groups["days"].Value);
        if (days.EndsWith(')'))
            return null;

        var label = Text(cells.Groups["rest"].Value);
        if (label.Contains("Meeting", StringComparison.Ordinal))
            return null;
        if (label.Length > 0 && !label.StartsWith("Statement:", StringComparison.Ordinal))
            throw new InvalidDataException(
                $"The Committee's calendar marks a meeting of {year} as \"{label}\"."
            );

        // "April" and "28-29", or "Apr/May" and "30-1" across two months. The asterisk marks a
        // meeting with economic projections.
        var month = Text(cells.Groups["month"].Value).Split('/')[^1];
        var day = days.TrimEnd('*').Split('-')[^1];
        return DateOnly.TryParseExact(
            $"{month} {day} {year}",
            ["MMMM d yyyy", "MMM d yyyy"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date
        )
            ? date
            : throw new InvalidDataException(
                $"The Committee's calendar states a meeting on \"{month} {days}\" of {year}."
            );
    }

    private static string Text(string html) =>
        Whitespace().Replace(WebUtility.HtmlDecode(Tag().Replace(html, " ")), " ").Trim();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex Comment();

    [GeneratedRegex(
        @">\s*(?<year>20\d\d) FOMC Meetings\s*<(?<rows>.*?)<div class=""panel-footer"">",
        RegexOptions.Singleline
    )]
    private static partial Regex YearPanel();

    [GeneratedRegex(@"(?=<div [^>]*\bfomc-meeting__month\b)")]
    private static partial Regex MeetingRow();

    [GeneratedRegex(
        @"^<div [^>]*>(?<month>.*?)</div>\s*<div [^>]*\bfomc-meeting__date\b[^>]*>(?<days>.*?)</div>(?<rest>.*)$",
        RegexOptions.Singleline
    )]
    private static partial Regex MeetingCells();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
