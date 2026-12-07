namespace Equibles.Fred.Data;

// The European Central Bank's euro reference rates. The ECB keys each daily rate EXR.D.{currency}.EUR.SP00.A and states
// it as units of the currency per one euro; the set of currencies is whatever the ECB lists, so a currency has a rate
// only once the import stored its series, and a series marked Discontinued holds history the ECB no longer extends.
public static class EuroExchangeRates
{
    public const string SeriesIdPrefix = "ECB-";
    public const string Dataflow = "EXR";

    // FREQ.CURRENCY.CURRENCY_DENOM.EXR_TYPE.EXR_SUFFIX with the currency left open: every daily euro spot rate.
    public const string ListKey = "D..EUR.SP00.A";

    private static readonly string[] KeyTemplate = $"{Dataflow}.{ListKey}".Split('.');
    private const int CurrencyPosition = 2;

    // The public id of the rate that states a currency per euro, e.g. ECB-EXR.D.PLN.EUR.SP00.A for PLN.
    public static string SeriesId(string currency)
    {
        var parts = (string[])KeyTemplate.Clone();
        parts[CurrencyPosition] = currency?.Trim().ToUpperInvariant();
        var seriesId = SeriesIdPrefix + string.Join('.', parts);
        return CurrencyOf(seriesId) != null
            ? seriesId
            : throw new ArgumentException(
                $"'{currency}' is not a three-letter currency code.",
                nameof(currency)
            );
    }

    // The currency a public id or ECB series key states per euro, or null for any other series.
    public static string CurrencyOf(string seriesIdOrKey)
    {
        var key = seriesIdOrKey?.Trim().ToUpperInvariant();
        if (key?.StartsWith(SeriesIdPrefix, StringComparison.Ordinal) == true)
            key = key[SeriesIdPrefix.Length..];
        var parts = key?.Split('.');
        if (
            parts?.Length != KeyTemplate.Length
            || parts.Where((part, i) => i != CurrencyPosition && part != KeyTemplate[i]).Any()
        )
            return null;
        var currency = parts[CurrencyPosition];
        return currency.Length == 3 && currency.All(char.IsAsciiLetterUpper) ? currency : null;
    }

    // Euros per one unit of the currency, or null for a missing or non-positive observation.
    public static decimal? EurosPerUnit(decimal? unitsPerEuro) =>
        unitsPerEuro is > 0m ? 1m / unitsPerEuro : null;
}
