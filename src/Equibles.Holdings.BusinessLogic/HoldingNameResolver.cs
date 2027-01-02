using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.BusinessLogic.Intelligence;
using Equibles.Holdings.BusinessLogic.Intelligence.Models;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>Names a batch of 13F holdings without treating a fund's issuer as the held product.</summary>
[Service]
public sealed class HoldingNameResolver(
    EquityIssuerRepository issuers,
    FundSeriesRepository fundSeries = null
)
{
    /// <summary>
    /// Returns one entry per requested issuer and listed ticker, including null names for funds
    /// whose product name is unproved. A null ticker resolves to the issuer's primary ticker.
    /// An optional host source can supply verified product names by exact listing ID.
    /// <see cref="HoldingName.IsFund"/> is the FundSecurities classification, not a name match.
    /// </summary>
    public async Task<IReadOnlyDictionary<HolderSecurityKey, HoldingName>> Resolve(
        IEnumerable<HolderSecurityKey> holdings,
        Func<
            IReadOnlyCollection<Guid>,
            CancellationToken,
            Task<IReadOnlyDictionary<Guid, string>>
        > resolveProductNames = null,
        CancellationToken cancellationToken = default
    )
    {
        var requested = holdings.ToHashSet();
        if (requested.Count == 0)
            return new Dictionary<HolderSecurityKey, HoldingName>();

        var issuerIds = requested.Select(key => key.IssuerId).Distinct().ToArray();
        var issuerLabels = await issuers
            .GetIssuerRows()
            .Where(issuer => issuerIds.Contains(issuer.Id))
            .Select(issuer => new
            {
                issuer.Id,
                issuer.Name,
                PrimaryTicker = UsEquityDirectory.MainLine(issuer).Ticker,
            })
            .ToDictionaryAsync(issuer => issuer.Id, cancellationToken);
        var byHolding = requested.ToDictionary(
            key => key,
            key => new HolderSecurityKey(
                key.IssuerId,
                key.ListedTicker ?? issuerLabels.GetValueOrDefault(key.IssuerId)?.PrimaryTicker
            )
        );
        var funds = await FundSecurities.Load(
            issuers.GetIssuerRows(),
            fundSeries?.GetAll(),
            issuerIds,
            cancellationToken,
            includeFormerReferenceListings: true
        );
        var products = byHolding.Values.Where(funds.IsFund).ToHashSet();
        var hostNames = await LoadHostNames(products, resolveProductNames, cancellationToken);
        var seriesNames =
            fundSeries == null
                ? null
                : await fundSeries.LoadHoldingNames(
                    products.Where(key => !hostNames.ContainsKey(key)),
                    cancellationToken
                );

        return byHolding.ToDictionary(
            pair => pair.Key,
            pair =>
            {
                var isFund = products.Contains(pair.Value);
                var name = isFund
                    ? hostNames.GetValueOrDefault(pair.Value)
                        ?? seriesNames?.GetValueOrDefault(pair.Value)
                    : issuerLabels.GetValueOrDefault(pair.Key.IssuerId)?.Name;
                return new HoldingName(name, isFund);
            }
        );
    }

    private async Task<Dictionary<HolderSecurityKey, string>> LoadHostNames(
        IReadOnlySet<HolderSecurityKey> products,
        Func<
            IReadOnlyCollection<Guid>,
            CancellationToken,
            Task<IReadOnlyDictionary<Guid, string>>
        > resolveProductNames,
        CancellationToken cancellationToken
    )
    {
        if (products.Count == 0 || resolveProductNames == null)
            return [];

        var ownerIds = products.Select(key => key.IssuerId).Distinct().ToArray();
        var tickers = products
            .Select(key => key.ListedTicker)
            .OfType<string>()
            .Distinct()
            .ToArray();
        var listings = await issuers
            .GetListings()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && ownerIds.Contains(listing.Security.EquityIssuerId)
                && tickers.Contains(listing.Ticker)
            )
            .Select(listing => new
            {
                listing.Id,
                listing.Ticker,
                listing.Security.EquityIssuerId,
            })
            .ToListAsync(cancellationToken);
        var listingIds = listings
            .GroupBy(listing => new HolderSecurityKey(listing.EquityIssuerId, listing.Ticker))
            .Where(group => products.Contains(group.Key) && group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Id);
        if (listingIds.Count == 0)
            return [];

        var names = await resolveProductNames(listingIds.Values, cancellationToken);
        return listingIds
            .Select(pair => (Key: pair.Key, Name: names?.GetValueOrDefault(pair.Value)))
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Name))
            .ToDictionary(pair => pair.Key, pair => pair.Name);
    }
}
