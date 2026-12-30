using System.Globalization;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Data.Helpers;

/// <summary>
/// The ID of a US listing, given where a ticker goes: the one name that stays exact once a ticker is reused, for a line
/// that trades and one that ended, with or without a delisting date. It is longer than any ticker
/// (<see cref="TickerNormalizer.MaxListedLength"/>), so it never names one, and a text that is no ID is read as a ticker.
/// </summary>
public static class UsListingId
{
    public static bool TryParse(string symbol, out Guid listingId) =>
        Guid.TryParseExact(symbol?.Trim(), "D", out listingId);

    public static string NotFound(Guid listingId) =>
        $"No US listing has the listing ID '{listingId}'.";

    /// <summary>
    /// How an answer names one listing: its company, ticker, what became of it and its ID. A caller that knows the US ticker
    /// the company trades under now passes it as <paramref name="currentUsTicker"/>, and an ended listing under another
    /// ticker is then named by it instead of by its end.
    /// </summary>
    public static string Describe(
        string companyName,
        EquityListing listing,
        string currentUsTicker = null
    )
    {
        var status =
            listing.Active ? "active"
            : !string.IsNullOrWhiteSpace(currentUsTicker) && currentUsTicker != listing.Ticker
                ? $"now listed as {currentUsTicker}"
            : listing.DelistedOn is { } day
                ? $"delisted on {day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : "delisted, no date on record";
        return $"{companyName} ({listing.Ticker}), {status}, listing ID {listing.Id}";
    }

    /// <summary>
    /// What an answer prints for a request: the request itself, or <paramref name="ticker"/>, the one the read took, in
    /// place of an ID.
    /// </summary>
    public static string Printed(string requested, string ticker) =>
        TryParse(requested, out _) ? ticker : requested;
}
