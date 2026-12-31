using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// Who may rank in the market-wide 13F boards today, under which symbol and by which name.
/// </summary>
[Service]
public class RankedSecurityDirectory
{
    private readonly EquityIssuerRepository _issuerRepository;
    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly FundSeriesRepository _fundSeriesRepository;

    // Optional: without the series, only a fund that is its whole trust has a name.
    public RankedSecurityDirectory(
        EquityIssuerRepository issuerRepository,
        InstitutionalHoldingRepository holdingRepository,
        FundSeriesRepository fundSeriesRepository = null
    )
    {
        _issuerRepository = issuerRepository;
        _holdingRepository = holdingRepository;
        _fundSeriesRepository = fundSeriesRepository;
    }

    /// <summary>
    /// The ranking without the companies that left the current US directory and the products whose
    /// own listing ended or moved to another issuer, past quarters included. A cached ranking goes
    /// through here on every request, since the directory changes without a new generation.
    /// </summary>
    public async Task<MarketRanking> Current(
        MarketRanking ranking,
        CancellationToken cancellationToken = default
    )
    {
        var ranked = ranking
            .Activity.Select(row => row.Security)
            .Concat(ranking.Churn.Select(row => row.Security))
            .ToHashSet();
        var companyIds = ranked
            .Where(security => security.EquityListingId == null)
            .Select(security => security.EquityIssuerId)
            .ToArray();
        var listingIds = ListingIds(ranked);
        var current = (
            await _issuerRepository
                .GetCurrentUsDirectoryByIds(companyIds)
                .Select(issuer => issuer.Id)
                .ToListAsync(cancellationToken)
        )
            .Select(issuerId => new RankedSecurity(issuerId, null))
            .ToHashSet();
        var listings = await _issuerRepository
            .GetListings()
            .Where(listing =>
                listingIds.Contains(listing.Id)
                && listing.Active
                && listing.MarketCountryCode == "US"
            )
            .Select(listing => new { listing.Id, listing.Security.EquityIssuerId })
            .ToListAsync(cancellationToken);
        current.UnionWith(
            listings.Select(listing => new RankedSecurity(listing.EquityIssuerId, listing.Id))
        );
        return new MarketRanking(
            ranking.Activity.Where(row => current.Contains(row.Security)).ToList(),
            ranking.Churn.Where(row => current.Contains(row.Security)).ToList()
        );
    }

    /// <summary>
    /// The symbol and name of each ranked security. A company reads as it does today. A product
    /// reads its listing's current symbol, and its own name: the host's, else its one fund series',
    /// else the issuer's where the product presents the issuer and is its only one. It is never
    /// named after its trust or a sibling.
    /// </summary>
    /// <param name="productNames">
    /// The names a host with its own source of them resolved, by listing ID; null without one.
    /// </param>
    public async Task<IReadOnlyDictionary<RankedSecurity, RankedSecurityLabel>> Label(
        IEnumerable<RankedSecurity> securities,
        IReadOnlyDictionary<Guid, string> productNames = null,
        CancellationToken cancellationToken = default
    )
    {
        var requested = securities.ToHashSet();
        var issuerIds = requested.Select(security => security.EquityIssuerId).Distinct().ToArray();
        var listingIds = ListingIds(requested);
        var issuers = await _issuerRepository
            .GetIssuerRows()
            .Where(issuer => issuerIds.Contains(issuer.Id))
            .Select(issuer => new
            {
                issuer.Id,
                issuer.Name,
                MainLineId = (Guid?)UsEquityDirectory.MainLine(issuer).Id,
                UsEquityDirectory.MainLine(issuer).Ticker,
            })
            .ToDictionaryAsync(issuer => issuer.Id, cancellationToken);
        var tickers = await _issuerRepository
            .GetListings()
            .Where(listing => listingIds.Contains(listing.Id))
            .Select(listing => new { listing.Id, listing.Ticker })
            .ToDictionaryAsync(listing => listing.Id, listing => listing.Ticker, cancellationToken);

        var products = requested
            .Where(security => security.EquityListingId is { } id && tickers.ContainsKey(id))
            .ToList();
        var seriesNames =
            _fundSeriesRepository == null
                ? new Dictionary<(Guid, string), string>()
                : await _fundSeriesRepository.LoadNames(
                    products.Select(product =>
                        (product.EquityIssuerId, tickers[product.EquityListingId.Value])
                    ),
                    cancellationToken
                );
        var productCounts = await _holdingRepository.Get13FProductCounts(
            products.Select(product => product.EquityIssuerId).Distinct().ToArray(),
            cancellationToken
        );

        var labels = new Dictionary<RankedSecurity, RankedSecurityLabel>();
        foreach (var security in requested)
        {
            if (!issuers.TryGetValue(security.EquityIssuerId, out var issuer))
                continue;
            if (security.EquityListingId is not { } listingId)
            {
                labels[security] = new(issuer.Ticker, issuer.Name);
                continue;
            }
            if (!tickers.TryGetValue(listingId, out var ticker))
                continue;
            var isWholeIssuer =
                issuer.MainLineId == listingId
                && productCounts.GetValueOrDefault(security.EquityIssuerId) == 1;
            labels[security] = new(
                ticker,
                NullIfBlank(productNames?.GetValueOrDefault(listingId))
                    ?? seriesNames.GetValueOrDefault((security.EquityIssuerId, ticker))
                    ?? (isWholeIssuer ? NullIfBlank(issuer.Name) : null)
            );
        }
        return labels;
    }

    private static Guid[] ListingIds(IEnumerable<RankedSecurity> securities) =>
        securities
            .Where(security => security.EquityListingId != null)
            .Select(security => security.EquityListingId.Value)
            .ToArray();

    private static string NullIfBlank(string name) => string.IsNullOrWhiteSpace(name) ? null : name;
}
