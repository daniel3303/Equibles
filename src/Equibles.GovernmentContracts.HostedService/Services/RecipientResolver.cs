using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.GovernmentContracts.HostedService.Services;

/// <summary>
/// Resolves a USAspending recipient name to a public company in our <c>CommonStock</c>
/// universe via an exact normalised-name match. Builds the lookup once per import cycle.
/// Names that normalise to the same key for more than one distinct stock are treated as
/// ambiguous and dropped, so a wrong link is never asserted.
/// </summary>
[Service]
public class RecipientResolver
{
    private readonly IServiceScopeFactory _scopeFactory;

    public RecipientResolver(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task<IReadOnlyDictionary<string, Guid>> BuildLookup(
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repository =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        var stocks = await repository
            .GetCurrentUsListedCompanies()
            .Where(s => s.Name != null)
            .Select(s => new { s.Id, s.Name })
            .ToListAsync(cancellationToken);
        return ToLookup(stocks.Select(stock => (stock.Id, stock.Name)));
    }

    /// <summary>
    /// The lookup of <see cref="BuildLookup"/> with each company's domicile beside it, for the
    /// subaward parties: a party's own name names a company only when EDGAR gives that company
    /// a business address in the United States.
    /// </summary>
    public async Task<SubcontractIssuerDirectory> BuildSubcontractDirectory(
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repository =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var issuers = await repository
            .GetCurrentUsListedCompanies()
            .Where(issuer => issuer.Name != null)
            .Select(issuer => new
            {
                issuer.Id,
                issuer.Name,
                issuer.BusinessStateOrCountry,
            })
            .ToListAsync(cancellationToken);
        return new SubcontractIssuerDirectory(
            ToLookup(issuers.Select(issuer => (issuer.Id, issuer.Name))),
            issuers
                .Where(issuer => EdgarStateCodes.IsUnitedStates(issuer.BusinessStateOrCountry))
                .Select(issuer => issuer.Id)
                .ToHashSet()
        );
    }

    /// <summary>
    /// The same exact normalised-name lookup over issuers with an active, verified listing on a
    /// Canadian exchange, for Government of Canada contracts. Canada publishes no parent
    /// registry, so a subsidiary's own name never reaches its listed parent.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, Guid>> BuildCanadianLookup(
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository repository =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var issuers = await repository
            .GetAll()
            .Where(issuer =>
                issuer.Name != null
                && issuer.Securities.Any(security =>
                    security.Listings.Any(listing =>
                        listing.Active
                        && listing.MarketCountryCode == "CA"
                        && listing.IdentityState == EquityIdentityState.Verified
                    )
                )
            )
            .Select(issuer => new { issuer.Id, issuer.Name })
            .ToListAsync(cancellationToken);
        return ToLookup(issuers.Select(issuer => (issuer.Id, issuer.Name)));
    }

    // Names that normalise to the same key for more than one issuer are dropped, so a wrong link is never asserted.
    private static IReadOnlyDictionary<string, Guid> ToLookup(
        IEnumerable<(Guid Id, string Name)> stocks
    )
    {
        var lookup = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);

        foreach (var stock in stocks)
        {
            var key = RecipientNameNormalizer.Normalize(stock.Name);
            if (key == null)
                continue;

            if (lookup.TryGetValue(key, out var existingId))
            {
                if (existingId != stock.Id)
                    ambiguous.Add(key);
            }
            else
            {
                lookup[key] = stock.Id;
            }
        }

        foreach (var key in ambiguous)
            lookup.Remove(key);

        return lookup;
    }

    public static Guid? Resolve(string recipientName, IReadOnlyDictionary<string, Guid> lookup)
    {
        var key = RecipientNameNormalizer.Normalize(recipientName);
        if (key == null)
            return null;

        return lookup.TryGetValue(key, out var id) ? id : null;
    }

    /// <summary>
    /// Resolves a recipient through its SAM-registered parent name(s) when the recipient's
    /// own name matched nothing. Each candidate name goes through the same exact normalised
    /// lookup; the match holds only when every resolving candidate lands on ONE stock —
    /// parents that resolve to different companies (ownership moved between listed parents
    /// over the registration history) are ambiguous and dropped, so a wrong link is never
    /// asserted.
    /// </summary>
    public static Guid? ResolveViaParents(
        IEnumerable<string> parentNames,
        IReadOnlyDictionary<string, Guid> lookup
    )
    {
        Guid? resolved = null;
        foreach (var name in parentNames)
        {
            var id = Resolve(name, lookup);
            if (id == null)
                continue;
            if (resolved != null && resolved != id)
                return null;
            resolved = id;
        }

        return resolved;
    }
}
