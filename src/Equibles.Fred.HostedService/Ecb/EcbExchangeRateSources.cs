using System.Globalization;
using Equibles.Fred.Data;

namespace Equibles.Fred.HostedService.Ecb;

// A rate the ECB lists, with the title and units composed from its own codelist names and the newest day it states,
// with or without a rate.
public sealed record EcbListedSeries(
    string Key,
    string Currency,
    string Frequency,
    string Title,
    string Units,
    DateOnly LastObservation
);

// The ECB Data Portal's SDMX-JSON answers for its euro reference rates. Every series must be a daily euro spot rate
// (EuroExchangeRates' key), so an answer about anything else is refused rather than stored under a rate's id.
public static class EcbExchangeRateSources
{
    // Every rate the ECB lists, each with its newest observation, and the series metadata the titles come from.
    public static Uri ListAddress() =>
        EcbDataPortal.DataUrl(
            EuroExchangeRates.Dataflow,
            EuroExchangeRates.ListKey,
            "lastNObservations=1&format=jsondata"
        );

    // One rate's observations, or every listed rate's with the list key; all of them when no start is given.
    public static Uri ObservationsAddress(string seriesKey, DateOnly? from)
    {
        var start = from is { } date
            ? $"&startPeriod={date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : "";
        return EcbDataPortal.DataUrl(
            EuroExchangeRates.Dataflow,
            seriesKey,
            $"format=jsondata&detail=dataonly{start}"
        );
    }

    public static IReadOnlyList<EcbListedSeries> ParseList(string json)
    {
        var listed = ReadExchangeRates(json)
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
                    series.Points.Count > 0
                        ? series.Points.Max(point => point.Date)
                        : throw new InvalidDataException(
                            $"The ECB lists {series.Key} without its newest observation."
                        )
                );
            })
            .ToList();
        return listed.Count > 0
            ? listed
            : throw new InvalidDataException("The ECB listed no euro reference rate.");
    }

    // The ECB answers an empty body when the window holds no observation for the key; a day it did not set a rate
    // (a TARGET holiday) is kept without a value.
    public static IReadOnlyDictionary<string, IReadOnlyList<IndicatorPoint>> ParseObservations(
        string json
    ) =>
        string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, IReadOnlyList<IndicatorPoint>>()
            : ReadExchangeRates(json).ToDictionary(series => series.Key, series => series.Points);

    private static IReadOnlyList<EcbSdmxSeries> ReadExchangeRates(string json)
    {
        var decoded = EcbSdmxDecoder.Read(json, EuroExchangeRates.Dataflow);
        foreach (var series in decoded)
        {
            if (EuroExchangeRates.CurrencyOf(series.Key) != series.Dimension("CURRENCY").Id)
                throw new InvalidDataException(
                    $"The ECB answered {series.Key}, which is not a daily euro reference rate."
                );
        }
        return decoded;
    }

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
}
