using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Equibles.Fred.HostedService.Ecb;

// Decodes SDMX-JSON responses from the ECB Data Portal across daily/businessweek (yyyy-MM-dd) and monthly (yyyy-MM)
// dataflows while keeping the publisher's exact decimal precision.
public static class EcbSdmxDecoder
{
    public static IReadOnlyList<EcbSdmxSeries> Read(
        string json,
        string dataflow,
        bool monthlyPeriods = false
    )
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
        if (structure["links"] is JArray links)
        {
            foreach (var link in links.OfType<JObject>())
            {
                if (
                    (string)link["rel"] == "dataflow"
                    && (string)link["href"] is { Length: > 0 } href
                    && !href.Contains($"/{dataflow}/", StringComparison.Ordinal)
                )
                {
                    throw new InvalidDataException(
                        $"The ECB answered dataflow link '{href}' rather than {dataflow}."
                    );
                }
            }
        }

        var dimensions =
            structure["dimensions"]?["series"] as JArray
            ?? throw new InvalidDataException("The ECB answered no series dimensions.");
        if (
            structure["dimensions"]?["observation"]?.FirstOrDefault() is not JObject time
            || (string)time["id"] != "TIME_PERIOD"
            || time["values"] is not JArray periods
        )
            throw new InvalidDataException("The ECB answered observations without their dates.");
        var attributes = structure["attributes"]?["series"] as JArray ?? [];
        if (root["dataSets"]?.FirstOrDefault()?["series"] is not JObject series)
            throw new InvalidDataException("The ECB answered no series.");

        var dates = periods.Select(period => Period((string)period["id"], monthlyPeriods)).ToList();
        return series
            .Properties()
            .Select(entry => new EcbSdmxSeries(dataflow, entry, dimensions, attributes, dates))
            .ToList();
    }

    private static DateOnly Period(string value, bool monthlyPeriods)
    {
        if (monthlyPeriods)
        {
            return DateOnly.TryParseExact(
                value,
                "yyyy-MM",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var month
            )
                ? new DateOnly(month.Year, month.Month, 1)
                : throw new InvalidDataException(
                    $"The ECB stated a period '{value}' that is not a month."
                );
        }

        return DateOnly.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var day
        )
            ? day
            : throw new InvalidDataException(
                $"The ECB stated a period '{value}' that is not a day."
            );
    }
}
