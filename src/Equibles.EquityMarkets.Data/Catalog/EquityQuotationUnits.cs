namespace Equibles.EquityMarkets.Data.Catalog;

// Source currency tokens map to the stored ISO code plus the multiplier that turns a quote into major units;
// a token outside this table leaves the listing unverified rather than guessing a scale.
public static class EquityQuotationUnits
{
    private static readonly IReadOnlyDictionary<
        string,
        (string Currency, decimal Multiplier)
    > Units = new Dictionary<string, (string, decimal)>(StringComparer.Ordinal)
    {
        ["EUR"] = ("EUR", 1m),
        ["NOK"] = ("NOK", 1m),
        ["SEK"] = ("SEK", 1m),
        ["DKK"] = ("DKK", 1m),
        ["PLN"] = ("PLN", 1m),
        ["CZK"] = ("CZK", 1m),
        ["HUF"] = ("HUF", 1m),
        ["RON"] = ("RON", 1m),
        ["ISK"] = ("ISK", 1m),
        ["CHF"] = ("CHF", 1m),
        ["CAD"] = ("CAD", 1m),
        ["USD"] = ("USD", 1m),
        ["CNY"] = ("CNY", 1m),
        ["HKD"] = ("HKD", 1m),
        ["JPY"] = ("JPY", 1m),
        ["INR"] = ("INR", 1m),
        ["BRL"] = ("BRL", 1m),
        ["KRW"] = ("KRW", 1m),
        ["AUD"] = ("AUD", 1m),
        ["SGD"] = ("SGD", 1m),
        ["TWD"] = ("TWD", 1m),
        // The Indonesia Stock Exchange quotes whole rupiah per share: every close of its 18 December 2026 summary is a
        // whole number, and each traded line's value over its volume falls within its own low and high.
        ["IDR"] = ("IDR", 1m),
        // Whole dong, the unit of the Ho Chi Minh Stock Exchange's tick table; screens that show thousands restate it.
        ["VND"] = ("VND", 1m),
        ["ZAR"] = ("ZAR", 1m),
        ["ZAc"] = ("ZAR", 0.01m),
        ["MYR"] = ("MYR", 1m),
        ["THB"] = ("THB", 1m),
        ["MXN"] = ("MXN", 1m),
        ["NZD"] = ("NZD", 1m),
        ["SAR"] = ("SAR", 1m),
        ["QAR"] = ("QAR", 1m),
        ["KWD"] = ("KWD", 1m),
        ["KWF"] = ("KWD", 0.001m),
        ["TRY"] = ("TRY", 1m),
        ["CLP"] = ("CLP", 1m),
        ["AED"] = ("AED", 1m),
        ["GBP"] = ("GBP", 1m),
        ["GBp"] = ("GBP", 0.01m),
        ["GBX"] = ("GBP", 0.01m),
    };

    public static bool TryResolve(string token, out string currency, out decimal multiplier)
    {
        if (token != null && Units.TryGetValue(token, out var unit))
        {
            (currency, multiplier) = unit;
            return true;
        }
        currency = null;
        multiplier = 0m;
        return false;
    }

    public static bool Matches(string token, string currency, decimal? multiplier) =>
        TryResolve(token, out var resolvedCurrency, out var resolvedMultiplier)
        && resolvedCurrency == currency
        && resolvedMultiplier == multiplier;
}
