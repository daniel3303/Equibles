namespace Equibles.Fred.Data;

// The Federal Reserve's H.10 daily rate that states each currency in dollars. Every series quotes one direction, written
// here from its FRED title, so a quote is never inverted by guesswork; a currency H.10 does not publish has no entry.
public static class UsdExchangeRates
{
    public enum Quote
    {
        // "U.S. Dollars to One Euro": the observation is already dollars per unit.
        DollarsPerUnit,

        // "Japanese Yen to One U.S. Dollar": the observation is units per dollar.
        UnitsPerDollar,
    }

    public static IReadOnlyDictionary<string, (string SeriesId, Quote Quote)> SeriesByCurrency { get; } =
        new Dictionary<string, (string, Quote)>(StringComparer.Ordinal)
        {
            ["AUD"] = ("DEXUSAL", Quote.DollarsPerUnit),
            ["EUR"] = ("DEXUSEU", Quote.DollarsPerUnit),
            ["GBP"] = ("DEXUSUK", Quote.DollarsPerUnit),
            ["NZD"] = ("DEXUSNZ", Quote.DollarsPerUnit),
            ["BRL"] = ("DEXBZUS", Quote.UnitsPerDollar),
            ["CAD"] = ("DEXCAUS", Quote.UnitsPerDollar),
            ["CHF"] = ("DEXSZUS", Quote.UnitsPerDollar),
            ["CNY"] = ("DEXCHUS", Quote.UnitsPerDollar),
            ["DKK"] = ("DEXDNUS", Quote.UnitsPerDollar),
            ["HKD"] = ("DEXHKUS", Quote.UnitsPerDollar),
            ["INR"] = ("DEXINUS", Quote.UnitsPerDollar),
            ["JPY"] = ("DEXJPUS", Quote.UnitsPerDollar),
            ["KRW"] = ("DEXKOUS", Quote.UnitsPerDollar),
            ["MXN"] = ("DEXMXUS", Quote.UnitsPerDollar),
            ["MYR"] = ("DEXMAUS", Quote.UnitsPerDollar),
            ["NOK"] = ("DEXNOUS", Quote.UnitsPerDollar),
            ["SEK"] = ("DEXSDUS", Quote.UnitsPerDollar),
            ["SGD"] = ("DEXSIUS", Quote.UnitsPerDollar),
            ["THB"] = ("DEXTHUS", Quote.UnitsPerDollar),
            ["TWD"] = ("DEXTAUS", Quote.UnitsPerDollar),
            ["ZAR"] = ("DEXSFUS", Quote.UnitsPerDollar),
        };

    // Dollars per one unit of the currency, or null for a missing or non-positive observation.
    public static decimal? DollarsPerUnit(decimal? observation, Quote quote) =>
        observation is not > 0m
            ? null
            : quote == Quote.DollarsPerUnit
                ? observation
                : 1m / observation;
}
