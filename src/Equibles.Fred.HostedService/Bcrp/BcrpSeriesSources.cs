using System.Globalization;
using Equibles.Fred.Data;
using Equibles.Fred.Data.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.Fred.HostedService.Bcrp;

// A daily series the Central Reserve Bank of Peru publishes, described as the bank describes it. PublisherName is the
// name its API answers with, which tells the series an answer holds; Since is the first day worth asking for.
public sealed record BcrpRegisteredSeries(
    string Code,
    string PublisherName,
    string Title,
    string Units,
    FredSeriesCategory Category,
    DateOnly Since
)
{
    public string SeriesId => BcrpSeries.SeriesId(Code);

    public Uri PageAddress =>
        new($"https://estadisticas.bcrp.gob.pe/estadisticas/series/diarias/resultados/{Code}/html");
}

// One series of an answer, under the name the bank gives it, with a day it states without a value ("n.d.") kept empty.
public sealed record BcrpAnsweredSeries(string Name, IReadOnlyList<IndicatorPoint> Points);

// The BCRPData series API: any of the bank's daily series by code, read as stated, never through the machine's culture.
public static class BcrpSeriesSources
{
    private const string ApiAddress = "https://estadisticas.bcrp.gob.pe/estadisticas/series/api/";
    private const string NoValue = "n.d.";

    // Both start on 1997-01-02; the bank states every earlier business day without a value.
    public static readonly IReadOnlyList<BcrpRegisteredSeries> Registered =
    [
        new(
            BcrpSeries.GoldCode,
            "Cotizaciones internacionales - Oro (Londres, US$ por onzas troy)",
            "International Quotations: Gold (London)",
            "US Dollars per Troy Ounce",
            FredSeriesCategory.Commodities,
            new DateOnly(1997, 1, 1)
        ),
        new(
            BcrpSeries.SilverCode,
            "Cotizaciones internacionales - Plata (H.Harman, US$ por onzas troy)",
            "International Quotations: Silver",
            "US Dollars per Troy Ounce",
            FredSeriesCategory.Commodities,
            new DateOnly(1997, 1, 1)
        ),
    ];

    // The bank writes months in English except September ("Set"), and Spanish abbreviations elsewhere on the same service.
    private static readonly Dictionary<string, int> Months = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Jan"] = 1,
        ["Ene"] = 1,
        ["Feb"] = 2,
        ["Mar"] = 3,
        ["Apr"] = 4,
        ["Abr"] = 4,
        ["May"] = 5,
        ["Jun"] = 6,
        ["Jul"] = 7,
        ["Aug"] = 8,
        ["Ago"] = 8,
        ["Sep"] = 9,
        ["Set"] = 9,
        ["Oct"] = 10,
        ["Nov"] = 11,
        ["Dec"] = 12,
        ["Dic"] = 12,
    };

    // Every business day of one series from one day to another, both included; the API takes up to ten codes of one
    // frequency, but one a call keeps each answer about the series asked for.
    public static Uri Address(string code, DateOnly from, DateOnly to) =>
        new($"{ApiAddress}{Uri.EscapeDataString(code)}/json/{Day(from)}/{Day(to)}/ing");

    // The answer's series in the order the bank lists them, which need not be the order asked: each period's values follow
    // the configuration's series list. Two-digit years fall in the century that puts them on or before the year of
    // `through`, the last day asked for. The body is JSON although the bank serves it as text/html.
    public static IReadOnlyList<BcrpAnsweredSeries> Parse(string json, DateOnly through)
    {
        JToken root;
        try
        {
            using var reader = new JsonTextReader(new StringReader(json))
            {
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Decimal,
            };
            root = JToken.ReadFrom(reader);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The BCRP answered something other than JSON.",
                exception
            );
        }
        if (
            root is not JObject answer
            || answer["config"]?["series"] is not JArray listed
            || listed.Count == 0
        )
            throw new InvalidDataException("The BCRP answered no series.");
        if (answer["periods"] is not JArray periods)
            throw new InvalidDataException("The BCRP answered no periods.");

        var names = listed
            .Select(series =>
                (string)series["name"]
                ?? throw new InvalidDataException("The BCRP answered a series without its name.")
            )
            .ToList();
        var points = names.Select(_ => new List<IndicatorPoint>()).ToList();
        foreach (var period in periods)
        {
            var date = Date((string)period["name"], through);
            if (period["values"] is not JArray values || values.Count != names.Count)
                throw new InvalidDataException(
                    $"The BCRP stated {date:yyyy-MM-dd} with another count of values than of series."
                );
            for (var i = 0; i < names.Count; i++)
                points[i].Add(new IndicatorPoint(date, Value((string)values[i], date)));
        }
        return names
            .Select(
                (name, i) =>
                    new BcrpAnsweredSeries(name, points[i].OrderBy(point => point.Date).ToList())
            )
            .ToList();
    }

    // Read as written, all its decimals kept: the configuration's "dec" is a display hint the values do not follow.
    private static decimal? Value(string value, DateOnly date) =>
        value?.Trim() is not { Length: > 0 } text || text == NoValue ? null
        : decimal.TryParse(
            text,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out var number
        )
            ? number
        : throw new InvalidDataException(
            $"The BCRP stated '{value}' for {date:yyyy-MM-dd}, which is not a number."
        );

    // "02.Jan.97", "01.Set.25": day, month abbreviation, two-digit year.
    private static DateOnly Date(string value, DateOnly through)
    {
        var parts = value?.Split('.');
        if (
            parts is not { Length: 3 }
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var day)
            || !Months.TryGetValue(parts[1], out var month)
            || parts[2].Length != 2
            || !int.TryParse(
                parts[2],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var year
            )
        )
            throw new InvalidDataException(
                $"The BCRP stated a period '{value}' that is not a day."
            );
        year += through.Year / 100 * 100;
        if (year > through.Year)
            year -= 100;
        return day >= 1 && day <= DateTime.DaysInMonth(year, month)
            ? new DateOnly(year, month, day)
            : throw new InvalidDataException(
                $"The BCRP stated a period '{value}' that is not a day."
            );
    }

    private static string Day(DateOnly date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
