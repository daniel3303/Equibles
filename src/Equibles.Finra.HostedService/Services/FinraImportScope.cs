using System.Security.Cryptography;
using System.Text;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.Finra.HostedService.Services;

public static class FinraImportScope
{
    // The scopes the listing importers write; the older "all", "tickers:" and "stocks:" markers are
    // retired, though the nowcast still admits "all".
    public const string AllTickersScope = "all";
    public const string ListingUniversePrefix = "listings:";
    public const string WholeUniverseKey = "listings:us";
    public const string ListingFilterPrefix = "listing-filter:";

    // The retired-listing backfill's own scopes. Readers of the live scopes match on the prefixes
    // above, so these must never start with one of them.
    public const string RetiredListingPrefix = "retired:";
    public const string RetiredListingFilterPrefix = "retired-filter:";

    public static bool IsFiltered(IReadOnlyCollection<string> configuredTickers) =>
        configuredTickers != null
        && configuredTickers.Any(ticker => !string.IsNullOrWhiteSpace(ticker));

    public static string ResolveListingUniverse(
        IReadOnlyDictionary<string, EquityListingReference> listings
    ) =>
        ResolveListingUniverse(
            listings.ToDictionary(
                row => row.Key,
                row => new ListedSecurityKey(row.Value.EquityIssuerId, row.Value.ListedTicker),
                StringComparer.Ordinal
            )
        );

    public static string ResolveListingImportScope(
        IReadOnlyDictionary<string, EquityListingReference> listings,
        IReadOnlyCollection<string> configuredTickers
    ) =>
        ResolveListingImportScope(
            listings.ToDictionary(
                row => row.Key,
                row => new ListedSecurityKey(row.Value.EquityIssuerId, row.Value.ListedTicker),
                StringComparer.Ordinal
            ),
            configuredTickers
        );

    public static string Resolve(IReadOnlyCollection<string> tickers)
    {
        if (tickers == null || tickers.Count == 0)
            return AllTickersScope;

        var normalized = NormalizeTickers(tickers);
        if (normalized.Count == 0)
            return AllTickersScope;

        var payload = string.Join('\n', normalized);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return $"tickers:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    public static string ResolveStockUniverse(IReadOnlyDictionary<string, Guid> stocks)
    {
        ArgumentNullException.ThrowIfNull(stocks);

        var payload = string.Join(
            '\n',
            stocks
                .OrderBy(stock => stock.Key, StringComparer.Ordinal)
                .Select(stock => $"{stock.Key}\0{stock.Value:N}")
        );
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return $"stocks:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    public static string ResolveListingUniverse(
        IReadOnlyDictionary<string, ListedSecurityKey> listings
    )
    {
        ArgumentNullException.ThrowIfNull(listings);

        var payload = string.Join(
            '\n',
            listings
                .OrderBy(listing => listing.Key, StringComparer.Ordinal)
                .Select(listing =>
                    $"{listing.Key}\0{listing.Value.CommonStockId:N}\0{listing.Value.ListedTicker}"
                )
        );
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return $"{ListingUniversePrefix}{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    public static string ResolveListingImportScope(
        IReadOnlyDictionary<string, ListedSecurityKey> listings,
        IReadOnlyCollection<string> configuredTickers
    )
    {
        ArgumentNullException.ThrowIfNull(listings);
        ArgumentNullException.ThrowIfNull(configuredTickers);

        var normalizedTickers = NormalizeTickers(configuredTickers);
        if (normalizedTickers.Count == 0)
            return ResolveListingUniverse(listings);

        var payload =
            string.Join('\n', normalizedTickers)
            + "\n--resolved-listings--\n"
            + string.Join(
                '\n',
                listings
                    .OrderBy(listing => listing.Key, StringComparer.Ordinal)
                    .Select(listing =>
                        $"{listing.Key}\0{listing.Value.CommonStockId:N}\0{listing.Value.ListedTicker}"
                    )
            );
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return $"{ListingFilterPrefix}{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    /// <summary>
    /// The scope of one retired-listing date: the exact listings its symbols name, so the date is read
    /// again only when that set changes.
    /// </summary>
    public static string ResolveRetiredImportScope(
        IReadOnlyDictionary<string, EquityListingReference> admitted,
        IReadOnlyCollection<string> configuredTickers
    )
    {
        ArgumentNullException.ThrowIfNull(admitted);

        var normalizedTickers = NormalizeRetiredTickers(configuredTickers);
        var resolved = string.Join(
            '\n',
            admitted
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry =>
                    $"{entry.Key}\0{entry.Value.EquityListingId:N}\0{entry.Value.ListedTicker}"
                )
        );
        var (prefix, payload) =
            normalizedTickers.Count == 0
                ? (RetiredListingPrefix, resolved)
                : (
                    RetiredListingFilterPrefix,
                    string.Join('\n', normalizedTickers) + "\n--resolved-listings--\n" + resolved
                );
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return $"{prefix}{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    /// <summary>
    /// The configured filter as the retired-listing backfill matches and hashes it. Letter case stays:
    /// FINRA writes preferred suffixes in lowercase, so TpC and TPC filter different securities.
    /// </summary>
    public static List<string> NormalizeRetiredTickers(IReadOnlyCollection<string> tickers) =>
        (tickers ?? [])
            .Select(ticker => ticker?.Trim())
            .Where(ticker => !string.IsNullOrEmpty(ticker))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(ticker => ticker, StringComparer.Ordinal)
            .ToList();

    private static List<string> NormalizeTickers(IReadOnlyCollection<string> tickers) =>
        tickers
            .Select(ticker => ticker?.Trim().ToUpperInvariant())
            .Where(ticker => !string.IsNullOrEmpty(ticker))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(ticker => ticker, StringComparer.Ordinal)
            .ToList();
}
