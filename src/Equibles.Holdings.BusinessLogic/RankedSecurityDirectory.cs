using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.BusinessLogic.Intelligence;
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
    /// Those of the securities that may rank today: a company of the current US directory, and a
    /// product whose own listing is active and belongs to that issuer, for past quarters too. A
    /// cached ranking goes through here on every request, since the directory changes without a new
    /// generation.
    /// </summary>
    public async Task<IReadOnlySet<RankedSecurity>> Current(
        IEnumerable<RankedSecurity> securities,
        CancellationToken cancellationToken = default
    )
    {
        var ranked = securities.ToHashSet();
        var companyIds = ranked
            .Where(security => security.EquityListingId == null)
            .Select(security => security.EquityIssuerId)
            .ToArray();
        var listingIds = ListingIds(ranked);
        var companies = await _issuerRepository
            .GetCurrentUsDirectoryByIds(companyIds)
            .Select(issuer => issuer.Id)
            .ToListAsync(cancellationToken);
        var listings = await _issuerRepository
            .GetListings()
            .Where(listing =>
                listingIds.Contains(listing.Id)
                && listing.Active
                && listing.MarketCountryCode == "US"
            )
            .Select(listing => new { listing.Id, listing.Security.EquityIssuerId })
            .ToListAsync(cancellationToken);
        var current = companies.Select(issuerId => new RankedSecurity(issuerId, null)).ToHashSet();
        current.UnionWith(
            listings.Select(listing => new RankedSecurity(listing.EquityIssuerId, listing.Id))
        );
        current.IntersectWith(ranked);
        return current;
    }

    /// <summary>The ranking with only the rows that may rank today.</summary>
    public async Task<MarketRanking> Current(
        MarketRanking ranking,
        CancellationToken cancellationToken = default
    )
    {
        var current = await Current(
            ranking
                .Activity.Select(row => row.Security)
                .Concat(ranking.Churn.Select(row => row.Security)),
            cancellationToken
        );
        return new MarketRanking(
            ranking.Activity.Where(row => current.Contains(row.Security)).ToList(),
            ranking.Churn.Where(row => current.Contains(row.Security)).ToList()
        );
    }

    /// <summary>
    /// Those of the issuers that are funds themselves, by <see cref="FundSecurities"/>: a trust
    /// whose presenting line the product directory never marked still files fund reports, and a
    /// bank's listed notes make no fund of it.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> FundIssuers(
        IReadOnlyCollection<Guid> issuerIds,
        CancellationToken cancellationToken = default
    )
    {
        var funds = await FundSecurities.Load(
            _issuerRepository.GetIssuerRows(),
            _fundSeriesRepository?.GetAll(),
            issuerIds,
            cancellationToken
        );
        return issuerIds.Where(funds.IsFundIssuer).ToHashSet();
    }

    /// <summary>
    /// The symbol and name of each ranked security. A company reads as it does today. A product
    /// reads its listing's current symbol, and its own name: the host's, else its one fund series',
    /// else the issuer's where the product presents the issuer and is its only one. It is never
    /// named after its trust or a sibling.
    /// </summary>
    /// <param name="resolveProductNames">
    /// The host's own source of product names, by listing ID; null without one.
    /// </param>
    public async Task<IReadOnlyDictionary<RankedSecurity, RankedSecurityLabel>> Label(
        IEnumerable<RankedSecurity> securities,
        Func<
            IReadOnlyCollection<Guid>,
            Task<IReadOnlyDictionary<Guid, string>>
        > resolveProductNames = null,
        CancellationToken cancellationToken = default
    )
    {
        var requested = securities.ToHashSet();
        var issuerIds = requested.Select(security => security.EquityIssuerId).Distinct().ToArray();
        var listingIds = ListingIds(requested);
        var issuers = await _issuerRepository
            .GetIssuerRows()
            .Where(issuer => issuerIds.Contains(issuer.Id))
            .Select(issuer => new LabelledIssuer
            {
                Id = issuer.Id,
                Name = issuer.Name,
                MainLineId = UsEquityDirectory.MainLine(issuer).Id,
                Ticker = UsEquityDirectory.MainLine(issuer).Ticker,
            })
            .ToDictionaryAsync(issuer => issuer.Id, cancellationToken);
        var labels = requested
            .Where(security =>
                security.EquityListingId == null && issuers.ContainsKey(security.EquityIssuerId)
            )
            .ToDictionary(
                security => security,
                security => new RankedSecurityLabel(
                    issuers[security.EquityIssuerId].Ticker,
                    issuers[security.EquityIssuerId].Name
                )
            );
        if (listingIds.Length == 0)
            return labels;

        var byListing = requested.ToLookup(security => security.EquityListingId);
        var listings = await _issuerRepository
            .GetListings()
            .Where(listing => listingIds.Contains(listing.Id))
            .Select(listing => new { listing.Id, listing.Ticker })
            .ToListAsync(cancellationToken);
        var products = listings
            .SelectMany(listing =>
                byListing[listing.Id]
                    .Select(security => (Security: security, listing.Id, listing.Ticker))
            )
            .Where(product => issuers.ContainsKey(product.Security.EquityIssuerId))
            .ToList();
        var hostNames = resolveProductNames == null ? null : await resolveProductNames(listingIds);
        var seriesNames =
            _fundSeriesRepository == null
                ? new Dictionary<(Guid, string), string>()
                : await _fundSeriesRepository.LoadNames(
                    products.Select(product => (product.Security.EquityIssuerId, product.Ticker)),
                    cancellationToken
                );
        var productCounts = await _holdingRepository.Get13FProductCounts(
            products.Select(product => product.Security.EquityIssuerId).Distinct().ToArray(),
            cancellationToken
        );
        foreach (var (security, listingId, ticker) in products)
        {
            var issuer = issuers[security.EquityIssuerId];
            var isWholeIssuer =
                issuer.MainLineId == listingId && productCounts.GetValueOrDefault(issuer.Id) == 1;
            labels[security] = new(
                ticker,
                NullIfBlank(hostNames?.GetValueOrDefault(listingId))
                    ?? seriesNames.GetValueOrDefault((issuer.Id, ticker))
                    ?? (isWholeIssuer ? NullIfBlank(issuer.Name) : null)
            );
        }
        return labels;
    }

    private static Guid[] ListingIds(IEnumerable<RankedSecurity> securities) =>
        securities.Select(security => security.EquityListingId).OfType<Guid>().ToArray();

    private static string NullIfBlank(string name) => string.IsNullOrWhiteSpace(name) ? null : name;

    // Typed, since an issuer without a presentation has no main line to take an ID from.
    private sealed class LabelledIssuer
    {
        public Guid Id { get; init; }
        public string Name { get; init; }
        public Guid? MainLineId { get; init; }
        public string Ticker { get; init; }
    }
}
