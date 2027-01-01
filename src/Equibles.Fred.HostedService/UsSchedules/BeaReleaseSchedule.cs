using System.Globalization;
using Equibles.Core.Calendars;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.Fred.HostedService.UsSchedules;

/// <summary>The Bureau of Economic Analysis states each release's dates under its title.</summary>
public class BeaReleaseSchedule : IUsReleaseSchedule
{
    private const string DatesProperty = "release_dates";

    private static readonly IReadOnlyDictionary<string, int> Titles = new Dictionary<string, int>
    {
        ["Gross Domestic Product"] = BeaGdpReleaseSchedule.ReleaseId,
        ["Personal Income and Outlays"] = 54,
    };

    public string Publisher => "Bureau of Economic Analysis";

    public string Address => "https://apps.bea.gov/API/signup/release_dates.json";

    public IReadOnlyCollection<int> ReleaseIds { get; } = Titles.Values.ToHashSet();

    public UsScheduleReading Parse(string body)
    {
        var schedule = Read(body);
        var releases = Titles.ToDictionary(
            title => title.Value,
            title => ReleaseScheduleStatement.Spanning(Dates(schedule, title.Key))
        );
        var skipped = schedule
            .Properties()
            .Count(property => property.Value is JObject && !Titles.ContainsKey(property.Name));
        return new(releases, skipped);
    }

    private static JObject Read(string body)
    {
        try
        {
            // Dates stay text: Json.NET would turn them into local times before they are read here.
            using var reader = new JsonTextReader(new StringReader(body))
            {
                DateParseHandling = DateParseHandling.None,
            };
            return JObject.Load(reader);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The Bureau of Economic Analysis's schedule is not a JSON object.",
                exception
            );
        }
    }

    private static List<DateOnly> Dates(JObject schedule, string title)
    {
        if ((schedule[title] as JObject)?[DatesProperty] is not JArray stated || stated.Count == 0)
            throw new InvalidDataException(
                $"The Bureau of Economic Analysis's schedule states no dates for {title}."
            );
        return stated.Select(stamp => Date(title, stamp)).ToList();
    }

    private static DateOnly Date(string title, JToken stamp) =>
        DateTimeOffset.TryParse(
            stamp.Type == JTokenType.String ? (string)stamp : null,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var instant
        )
            ? UsMarketCalendar.EasternDate(instant)
            : throw new InvalidDataException(
                $"The Bureau of Economic Analysis's schedule states a date for {title} that does not parse."
            );
}
