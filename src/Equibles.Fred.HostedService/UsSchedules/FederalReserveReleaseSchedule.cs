using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.Fred.HostedService.UsSchedules;

/// <summary>
/// The Federal Reserve Board's calendar holds one entry per release and month, titled by the
/// release's code, with the month's days as a list.
/// </summary>
public class FederalReserveReleaseSchedule : IUsReleaseSchedule
{
    private const string StatisticalRelease = "Stat";

    private static readonly IReadOnlyDictionary<string, int> Codes = new Dictionary<string, int>
    {
        ["G.17"] = 13,
        ["H.10"] = 17,
        ["H.15"] = 18,
        ["H.4.1"] = 20,
        ["H.6"] = 21,
    };

    public string Publisher => "Federal Reserve Board";

    public string Address => "https://www.federalreserve.gov/json/calendar.json";

    public IReadOnlyCollection<int> ReleaseIds { get; } = Codes.Values.ToHashSet();

    public UsScheduleReading Parse(string body)
    {
        var listed = Entries(body)
            .Where(entry => Field(entry, "type") == StatisticalRelease)
            .Select(entry =>
                (
                    Code: Field(entry, "title").Split(" - ")[0].Trim(),
                    Month: Field(entry, "month"),
                    Days: Field(entry, "days")
                )
            )
            .ToList();
        var releases = listed
            .Where(entry => Codes.ContainsKey(entry.Code))
            .GroupBy(entry => Codes[entry.Code])
            .ToDictionary(
                release => release.Key,
                // The Board has left single months out (G.17 for September 2027), so a month
                // without an entry is not a month without a release.
                release =>
                    ReleaseScheduleStatement.ByMonth(
                        release.SelectMany(entry => Dates(entry.Month, entry.Days)).ToList()
                    )
            );
        if (Codes.FirstOrDefault(code => !releases.ContainsKey(code.Value)).Key is { } missing)
            throw new InvalidDataException(
                $"The Federal Reserve Board's calendar does not list {missing}."
            );
        return new(
            releases,
            listed.Select(entry => entry.Code).Distinct().Count(code => !Codes.ContainsKey(code))
        );
    }

    private static IEnumerable<JObject> Entries(string body)
    {
        try
        {
            // The file opens with a byte-order mark, which a decoder may leave in the text.
            return JObject.Parse(body.TrimStart('\uFEFF'))["events"] is JArray { Count: > 0 } events
                ? events.OfType<JObject>()
                : throw new InvalidDataException(
                    "The Federal Reserve Board's calendar holds no events."
                );
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The Federal Reserve Board's calendar is not a JSON object.",
                exception
            );
        }
    }

    private static string Field(JObject entry, string name) => ((string)entry[name] ?? "").Trim();

    private static IEnumerable<DateOnly> Dates(string month, string days)
    {
        var listed = days.Split(
            ',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries
        );
        if (listed.Length == 0)
            throw new InvalidDataException(
                $"The Federal Reserve Board's calendar states no day for a release in {month}."
            );
        foreach (var day in listed)
        {
            yield return DateOnly.TryParseExact(
                $"{month}-{day}",
                "yyyy-MM-d",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date
            )
                ? date
                : throw new InvalidDataException(
                    $"The Federal Reserve Board's calendar states a release on \"{month}-{day}\"."
                );
        }
    }
}
