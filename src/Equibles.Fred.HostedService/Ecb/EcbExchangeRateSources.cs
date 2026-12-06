using System.Globalization;
using Equibles.Fred.Data;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.Fred.HostedService.Ecb;

// A rate the ECB lists, with the title and units composed from its own codelist names and the newest day it states a
// rate for; that day is null when the newest day it states holds none, so it never reads as a day still to fetch.
public sealed record EcbListedSeries(
    string Key,
    string Currency,
    string Frequency,
    string Title,
    string Units,
    DateOnly? LastObservation
);

// The ECB Data Portal's SDMX-JSON answers for its euro reference rates. Every series must be a daily euro spot rate
// (EuroExchangeRates' key), so an answer about anything else is refused rather than stored under a rate's id.
public static class EcbExchangeRateSources
{
    private const string DataAddress = "https://data-api.ecb.europa.eu/service/data/";

    // Every rate the ECB lists, each with its newest observation, and the series metadata the titles come from.
    public static Uri ListAddress() =>
        new(
            $"{DataAddress}{EuroExchangeRates.Dataflow}/{EuroExchangeRates.ListKey}?lastNObservations=1&format=jsondata"
        );

    // One rate's observations, or every listed rate's with the list key; all of them when no start is given.
    public static Uri ObservationsAddress(string seriesKey, DateOnly? from)
    {
        var key = seriesKey.StartsWith(EuroExchangeRates.Dataflow + ".", StringComparison.Ordinal)
            ? seriesKey[(EuroExchangeRates.Dataflow.Length + 1)..]
            : seriesKey;
        var start = from is { } date
            ? $"&startPeriod={date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : "";
        return new(
            $"{DataAddress}{EuroExchangeRates.Dataflow}/{key}?format=jsondata&detail=dataonly{start}"
        );
    }

    public static IReadOnlyList<EcbListedSeries> ParseList(string json)
    {
        var listed = Read(json)
            .Select(series =>
            {
                var currency = series.Dimension("CURRENCY");
                var denominator = series.Dimension("CURRENCY_DENOM");
                // Values are stated in the currency's own units; a multiplier or another unit would break "per euro".
                var unit = series.Attribute("UNIT");
                if (unit.Id != currency.Id || series.Attribute("UNIT_MULT").Id is not (null or "0"))
                    throw new InvalidDataException(
                        $"The ECB states {series.Key} in a unit other than one {currency.Id}."
                    );
                var per = $"{unit.Name ?? currency.Name} per {Lowered(denominator.Name)}";
                var kind = RateKind(series.Attribute("TITLE_COMPL").Name);
                return new EcbListedSeries(
                    series.Key,
                    currency.Id,
                    series.Dimension("FREQ").Id,
                    kind == null ? per : $"{per} ({kind})",
                    per,
                    series.Points.Count == 0
                        ? throw new InvalidDataException(
                            $"The ECB lists {series.Key} without its newest observation."
                        )
                        : series
                            .Points.Where(point => point.Value != null)
                            .Max(point => (DateOnly?)point.Date)
                );
            })
            .ToList();
        return listed.Any(series => series.LastObservation != null)
            ? listed
            : throw new InvalidDataException("The ECB listed no euro reference rate.");
    }

    // The ECB answers an empty body when the window holds no observation for the key; a day it did not set a rate
    // (a TARGET holiday) is kept without a value, so a rate stored for that day can be cleared.
    public static IReadOnlyDictionary<string, IReadOnlyList<IndicatorPoint>> ParseObservations(
        string json
    ) =>
        string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, IReadOnlyList<IndicatorPoint>>()
            : Read(json).ToDictionary(series => series.Key, series => series.Points);

    // "ECB reference exchange rate, Polish zloty/Euro, 2.15 pm (C.E.T.)": the ECB's own words for what the rate is,
    // which tell its reference rates from the indicative rates it once published.
    private static string RateKind(string titleComplement)
    {
        var kind = titleComplement?.Split(',')[0].Trim();
        return string.IsNullOrEmpty(kind) ? null : kind;
    }

    // The codelist capitalizes a name as a list entry ("Euro"); mid-sentence it reads "euro", while "US dollar" stays.
    private static string Lowered(string name) =>
        name is { Length: > 1 } && name.Skip(1).All(character => !char.IsUpper(character))
            ? char.ToLowerInvariant(name[0]) + name[1..]
            : name;

    private static IEnumerable<SdmxSeries> Read(string json)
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
                "The ECB answered something other than JSON.",
                exception
            );
        }
        var structure =
            root["structure"] as JObject
            ?? throw new InvalidDataException("The ECB answered no structure.");
        var dimensions =
            structure["dimensions"]?["series"] as JArray
            ?? throw new InvalidDataException("The ECB answered no series dimensions.");
        var time = structure["dimensions"]?["observation"]?.FirstOrDefault();
        if ((string)time?["id"] != "TIME_PERIOD" || time["values"] is not JArray periods)
            throw new InvalidDataException("The ECB answered observations without their dates.");
        var attributes = structure["attributes"]?["series"] as JArray ?? [];
        if (root["dataSets"]?.FirstOrDefault()?["series"] is not JObject series)
            throw new InvalidDataException("The ECB answered no series.");

        var dates = periods.Select(period => Date((string)period["id"])).ToList();
        return series
            .Properties()
            .Select(entry => new SdmxSeries(entry, dimensions, attributes, dates))
            .ToList();
    }

    private static DateOnly Date(string value) =>
        DateOnly.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date
        )
            ? date
            : throw new InvalidDataException(
                $"The ECB stated a period '{value}' that is not a day."
            );

    // One series of an answer: its dimension and attribute values are positions into the structure's lists.
    private sealed class SdmxSeries
    {
        private readonly Dictionary<string, (string Id, string Name)> _dimensions = [];
        private readonly Dictionary<string, (string Id, string Name)> _attributes = [];

        public string Key { get; }
        public IReadOnlyList<IndicatorPoint> Points { get; }

        public SdmxSeries(
            JProperty entry,
            JArray dimensions,
            JArray attributes,
            IReadOnlyList<DateOnly> dates
        )
        {
            var positions = entry.Name.Split(':');
            if (positions.Length != dimensions.Count)
                throw new InvalidDataException(
                    $"The ECB keyed a series '{entry.Name}' over another set of dimensions."
                );
            var ids = new List<string>();
            for (var i = 0; i < positions.Length; i++)
            {
                var value = Value(dimensions[i]["values"], positions[i]);
                _dimensions[(string)dimensions[i]["id"]] = value;
                ids.Add(value.Id);
            }
            Key = $"{EuroExchangeRates.Dataflow}.{string.Join('.', ids)}";
            if (EuroExchangeRates.CurrencyOf(Key) != Dimension("CURRENCY").Id)
                throw new InvalidDataException(
                    $"The ECB answered {Key}, which is not a daily euro reference rate."
                );

            if (entry.Value["attributes"] is JArray stated)
            {
                for (var i = 0; i < Math.Min(stated.Count, attributes.Count); i++)
                {
                    if (stated[i].Type == JTokenType.Integer)
                        _attributes[(string)attributes[i]["id"]] = Value(
                            attributes[i]["values"],
                            (string)stated[i]
                        );
                }
            }

            Points =
                (entry.Value["observations"] as JObject)
                    ?.Properties()
                    .Select(observation => new IndicatorPoint(
                        dates[Position(observation.Name, dates.Count)],
                        observation.Value.FirstOrDefault()?.Type
                            is JTokenType.Float
                                or JTokenType.Integer
                            ? observation.Value[0]!.Value<decimal>()
                            : null
                    ))
                    .OrderBy(point => point.Date)
                    .ToList()
                ?? [];
        }

        public (string Id, string Name) Dimension(string id) =>
            _dimensions.TryGetValue(id, out var value)
                ? value
                : throw new InvalidDataException($"The ECB answered {Key} without its {id}.");

        public (string Id, string Name) Attribute(string id) => _attributes.GetValueOrDefault(id);

        private static (string Id, string Name) Value(JToken values, string position)
        {
            var list = values as JArray ?? [];
            var value = list[Position(position, list.Count)];
            return ((string)value["id"], (string)value["name"]);
        }

        private static int Position(string value, int count) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var position)
            && position < count
                ? position
                : throw new InvalidDataException(
                    $"The ECB stated a position '{value}' it never listed."
                );
    }
}
