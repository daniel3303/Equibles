using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Equibles.Fred.HostedService.Ecb;

// One series of an ECB SDMX-JSON answer: its dimension and attribute values are positions into the structure's lists,
// and each observation's key is an index into the answer's TIME_PERIOD list rather than a chronological array slot.
public sealed class EcbSdmxSeries
{
    private readonly Dictionary<string, (string Id, string Name)> _dimensions = [];
    private readonly Dictionary<string, (string Id, string Name)> _attributes = [];

    public string Key { get; }
    public IReadOnlyList<IndicatorPoint> Points { get; }

    public EcbSdmxSeries(
        string dataflow,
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
        var ids = new List<string>(positions.Length);
        for (var i = 0; i < positions.Length; i++)
        {
            var value = Value(dimensions[i]["values"], positions[i]);
            _dimensions[(string)dimensions[i]["id"]] = value;
            ids.Add(value.Id);
        }
        Key = $"{dataflow}.{string.Join('.', ids)}";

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

        var points = new List<IndicatorPoint>();
        if (entry.Value["observations"] is JObject observations)
        {
            var seenDates = new HashSet<DateOnly>();
            foreach (var observation in observations.Properties())
            {
                var date = dates[Position(observation.Name, dates.Count)];
                if (!seenDates.Add(date))
                {
                    throw new InvalidDataException(
                        $"The ECB stated duplicate observations of {Key} on {date:yyyy-MM-dd}."
                    );
                }
                points.Add(new IndicatorPoint(date, ObservationValue(observation.Value, Key)));
            }
            points.Sort((left, right) => left.Date.CompareTo(right.Date));
        }
        Points = points;
    }

    public (string Id, string Name) Dimension(string id) =>
        _dimensions.TryGetValue(id, out var value)
            ? value
            : throw new InvalidDataException($"The ECB answered {Key} without its {id}.");

    public bool TryGetDimension(string id, out (string Id, string Name) value) =>
        _dimensions.TryGetValue(id, out value);

    public (string Id, string Name) Attribute(string id) => _attributes.GetValueOrDefault(id);

    private static decimal? ObservationValue(JToken token, string key)
    {
        if (token is not JArray values)
            throw new InvalidDataException(
                $"The ECB stated an observation of {key} outside an array."
            );
        var first = values.FirstOrDefault();
        return first == null || first.Type == JTokenType.Null ? null
            : first.Type is JTokenType.Float or JTokenType.Integer ? first.Value<decimal>()
            : throw new InvalidDataException(
                $"The ECB stated '{first}' as an observation of {key}, which is not a number."
            );
    }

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
