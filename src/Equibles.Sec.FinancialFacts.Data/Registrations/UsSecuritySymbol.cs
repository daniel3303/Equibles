using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Registrations;

/// <summary>
/// A symbol one US listing of a security has, or had before its symbol changed. The former ones are the listing's own
/// recorded history (<see cref="EquityListingTickerAlias"/>), never its issuer's other symbols or a similar spelling.
/// </summary>
/// <param name="Active">Whether the listing trades under it now, so never true of a former one.</param>
public sealed record UsSecuritySymbol(
    Guid IssuerId,
    Guid SecurityId,
    string Symbol,
    bool Active,
    bool Former
)
{
    /// <summary>The symbols of every security of these issuers, retired listings included.</summary>
    public static async Task<List<UsSecuritySymbol>> Load(
        DbContext dbContext,
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken
    )
    {
        var lines = await dbContext
            .Set<EquityListing>()
            .AsNoTracking()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && issuerIds.Contains(listing.Security.EquityIssuerId)
            )
            .Select(listing => new
            {
                listing.Security.EquityIssuerId,
                listing.EquitySecurityId,
                listing.Ticker,
                listing.Active,
                Former = listing.TickerAliases.Select(alias => alias.Ticker).ToList(),
            })
            .ToListAsync(cancellationToken);
        return lines
            .SelectMany(line =>
                line.Former.Where(ticker => ticker != line.Ticker)
                    .Select(ticker => (Ticker: ticker, Active: false, Former: true))
                    .Prepend((line.Ticker, line.Active, Former: false))
                    .Select(held => new UsSecuritySymbol(
                        line.EquityIssuerId,
                        line.EquitySecurityId,
                        TickerNormalizer.NormalizeIdentity(held.Ticker),
                        held.Active,
                        held.Former
                    ))
            )
            .Where(symbol => symbol.Symbol != null)
            .ToList();
    }
}
