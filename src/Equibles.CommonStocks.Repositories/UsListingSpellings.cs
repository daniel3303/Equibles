using Equibles.CommonStocks.Data.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Repositories;

/// <summary>
/// How companies' US listings spell their symbols, looked up by the separator-free
/// <see cref="TickerNormalizer.NormalizeIdentity"/> form a filing is stored under: BRKB prints as BRK-B.
/// </summary>
public sealed class UsListingSpellings
{
    private readonly Dictionary<(Guid IssuerId, string Identity), string> _spellings;

    private UsListingSpellings(Dictionary<(Guid IssuerId, string Identity), string> spellings)
    {
        _spellings = spellings;
    }

    public static async Task<UsListingSpellings> Load(
        EquityIssuerRepository issuers,
        IEnumerable<Guid?> issuerIds,
        CancellationToken cancellationToken = default
    )
    {
        var ids = issuerIds.OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
            return new UsListingSpellings([]);

        var lines = await issuers
            .GetListings()
            .Where(line =>
                line.MarketCountryCode == "US" && ids.Contains(line.Security.EquityIssuerId)
            )
            .Select(line => new
            {
                line.Security.EquityIssuerId,
                line.Ticker,
                line.Active,
            })
            .ToListAsync(cancellationToken);

        var spellings = new Dictionary<(Guid IssuerId, string Identity), string>();
        foreach (
            var group in lines.GroupBy(line =>
                (line.EquityIssuerId, Identity: TickerNormalizer.NormalizeIdentity(line.Ticker))
            )
        )
        {
            // The line that trades names the symbol, not an ended duplicate such as BRKB beside BRK-B. Two spellings
            // left name neither.
            var candidates = group.Any(line => line.Active)
                ? group.Where(line => line.Active)
                : group;
            var tickers = candidates.Select(line => line.Ticker).Distinct().Take(2).ToList();
            if (group.Key.Identity != null && tickers.Count == 1)
                spellings.Add(group.Key, tickers[0]);
        }
        return new UsListingSpellings(spellings);
    }

    /// <summary>The listing's own spelling, or the filed symbol when no single US listing of the company matches it.</summary>
    public string Of(Guid? issuerId, string filedTicker) =>
        issuerId is { } id
        && TickerNormalizer.NormalizeIdentity(filedTicker) is { } identity
        && _spellings.TryGetValue((id, identity), out var listed)
            ? listed
            : filedTicker;
}
