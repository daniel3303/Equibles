using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

/// <summary>
/// Finds the rows of a directory pass whose import would store nothing new, so the pass writes only what differs.
/// <see cref="EquityDirectoryIdentityImporter"/> takes one transaction and over a dozen queries a row, behind one lock
/// every market shares, so a pass that rewrites an unchanged market cannot end inside its time limit when the database
/// is a network away. Skipping them also lets a cut pass go on from where it stopped. A row is returned only when every
/// field the import writes already holds; any doubt leaves it to the import, which refuses a conflict as it always did.
/// </summary>
internal sealed class EquityDirectoryUnchangedRows(IServiceScopeFactory scopeFactory)
{
    private const int BatchSize = 250;

    public async Task<IReadOnlyDictionary<EquityDirectoryListingInput, Guid>> Read(
        IReadOnlyCollection<EquityDirectoryListingInput> inputs,
        CancellationToken token = default
    )
    {
        var unchanged = new Dictionary<EquityDirectoryListingInput, Guid>();
        foreach (var source in inputs.GroupBy(input => input.Source))
        {
            foreach (var batch in source.Chunk(BatchSize))
                await ReadBatch(source.Key, batch, unchanged, token);
        }
        var changedCompanies = inputs
            .Where(input => !unchanged.ContainsKey(input))
            .Select(input => (input.Source, input.SourceIssuerIdentifier))
            .ToHashSet();
        return unchanged
            .Where(row =>
                !changedCompanies.Contains((row.Key.Source, row.Key.SourceIssuerIdentifier))
            )
            .ToDictionary();
    }

    private async Task ReadBatch(
        string source,
        IReadOnlyCollection<EquityDirectoryListingInput> inputs,
        Dictionary<EquityDirectoryListingInput, Guid> unchanged,
        CancellationToken token
    )
    {
        // Nothing is saved from this scope: the graph is tracked only so a listing is one instance wherever it appears.
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var issuerKeys = inputs.Select(input => input.SourceIssuerIdentifier).ToList();
        var securityKeys = inputs.Select(input => input.SourceSecurityIdentifier).ToList();
        var listingKeys = inputs.Select(input => input.SourceListingIdentifier).ToList();
        var issuerIds = await issuers
            .GetSourceIdentifiers()
            .Where(row => row.Source == source && issuerKeys.Contains(row.Identifier))
            .ToDictionaryAsync(row => row.Identifier, row => row.EquityIssuerId, token);
        var securityIds = await issuers
            .GetSecurityIdentifiers()
            .Where(row => row.Source == source && securityKeys.Contains(row.Identifier))
            .ToDictionaryAsync(row => row.Identifier, row => row.EquitySecurityId, token);
        var listingIds = await issuers
            .GetListingIdentifiers()
            .Where(row =>
                row.Source == source
                && row.IsDirectoryListed
                && listingKeys.Contains(row.Identifier)
            )
            .ToDictionaryAsync(row => row.Identifier, row => row.EquityListingId, token);
        var stored = await issuers
            .GetByIds(issuerIds.Values.Distinct().ToList())
            .ToDictionaryAsync(issuer => issuer.Id, token);
        var claims = await Claims.Read(issuers, inputs, token);
        var dateDiffIssuerIds = inputs
            .Where(input => input.ListedOn.HasValue && input.SourceIssuerIdentifier != null)
            .Select(input => new
            {
                Input = input,
                Issuer = stored.GetValueOrDefault(
                    issuerIds.GetValueOrDefault(input.SourceIssuerIdentifier)
                ),
            })
            .Where(row =>
                row.Issuer != null
                && row.Issuer.Securities.Any(security =>
                    security.Listings.Any(listing =>
                        listing.ListedOn.HasValue && listing.ListedOn != row.Input.ListedOn
                    )
                )
            )
            .Select(row => row.Issuer.Id)
            .Distinct()
            .ToList();
        var successions =
            dateDiffIssuerIds.Count == 0
                ? Enumerable.Empty<EquityIssuerSuccession>().ToLookup(row => row.EquityIssuerId)
                : (
                    await issuers
                        .GetSuccessions()
                        .Where(row => dateDiffIssuerIds.Contains(row.EquityIssuerId))
                        .ToListAsync(token)
                ).ToLookup(row => row.EquityIssuerId);
        foreach (var input in inputs.Where(Holds))
            unchanged.Add(input, issuerIds[input.SourceIssuerIdentifier]);

        bool Holds(EquityDirectoryListingInput input)
        {
            // The import validates a row, so one without its identifiers is left for it to refuse.
            if (
                input
                is not {
                    DelistedOn: null,
                    ProvisionalIssuer: false,
                    ExpectedFormerIssuerId: null,
                    SourceIssuerIdentifier: not null,
                    SourceSecurityIdentifier: not null,
                    SourceListingIdentifier: not null
                }
            )
                return false;
            var issuer = stored.GetValueOrDefault(
                issuerIds.GetValueOrDefault(input.SourceIssuerIdentifier)
            );
            var securityId = securityIds.GetValueOrDefault(input.SourceSecurityIdentifier);
            var listingId = listingIds.GetValueOrDefault(input.SourceListingIdentifier);
            var security = issuer?.Securities.SingleOrDefault(row => row.Id == securityId);
            var listing = security?.Listings.SingleOrDefault(row => row.Id == listingId);
            return listing != null
                && HoldsIssuer(input, issuer)
                && HoldsPresentation(input, issuer)
                && HoldsSecurity(input, security)
                && HoldsListing(input, issuer, security, listing, successions[issuer.Id])
                && HoldsQuotation(input, listing)
                && claims.Agree(input, issuer.Id);
        }
    }

    private static bool HoldsIssuer(EquityDirectoryListingInput input, EquityIssuer issuer) =>
        (input.ProvenIssuerId == null || input.ProvenIssuerId == issuer.Id)
        && (
            input.LegalEntityIdentifier == null
            || input.LegalEntityIdentifier == issuer.LegalEntityIdentifier
        )
        && issuer.Name == EquityDirectoryIdentityImporter.Name(issuer, input)
        && issuer.NameAliases.SequenceEqual(
            EquityDirectoryIdentityImporter.NameAliases(issuer, input),
            StringComparer.Ordinal
        );

    private static bool HoldsPresentation(EquityDirectoryListingInput input, EquityIssuer issuer) =>
        issuer.Presentation != null
        && EquityPresentationRule.Replacement(
            issuer,
            input.ExtendedSessionMarketIdentifierCodes,
            input.MarketCurrencies
        ) == null;

    private static bool HoldsSecurity(EquityDirectoryListingInput input, EquitySecurity security) =>
        (input.ProvenSecurityId == null || input.ProvenSecurityId == security.Id)
        && (input.SecurityType == null || input.SecurityType == security.SecurityType)
        && (input.Isin == null || input.Isin == security.Isin);

    private static bool HoldsListing(
        EquityDirectoryListingInput input,
        EquityIssuer issuer,
        EquitySecurity security,
        EquityListing listing,
        IEnumerable<EquityIssuerSuccession> successions
    ) =>
        listing is { Active: true, IsDirectoryListed: true, DelistedOn: null }
        && listing.IsSecondLine == input.SecondLine
        && (listing.SecondLineIsin == null || listing.SecondLineIsin == input.Isin)
        && listing.MarketIdentifierCode == input.MarketIdentifierCode
        && listing.MarketCountryCode == input.MarketCountryCode
        && listing.Ticker == input.Ticker
        && listing.IdentitySourceUrl == input.SourceUrl
        && (
            input.ListedOn == null
            || input.ListedOn == listing.ListedOn
            || EquityDirectoryAdmissionDate.AcceptsRestatedDate(
                input,
                issuer,
                security,
                listing,
                successions
            )
        );

    // A line is verified once it states both its currency and its unit, on a market whose prices are proven.
    private static bool HoldsQuotation(EquityDirectoryListingInput input, EquityListing listing) =>
        (input.TradingCurrency == null || input.TradingCurrency == listing.TradingCurrency)
        && (
            input.QuoteUnitMultiplier == null
            || input.QuoteUnitMultiplier == listing.QuoteUnitMultiplier
        )
        && (
            listing.IdentityState == EquityIdentityState.Verified
            || listing.TradingCurrency == null
            || listing.QuoteUnitMultiplier == null
            || EquityDirectoryIdentityImporter.AwaitsPrices(listing)
        );

    // Who else holds an identifier of these rows: the import refuses a row whose identifiers name two issuers, and only the
    // import may refuse. The database admits one holder of an ISIN and one active line of a symbol on a venue, so a stored
    // row has no rival for either.
    private sealed class Claims
    {
        private ILookup<string, Guid> _legalEntities;
        private ILookup<string, Guid> _isins;
        private ILookup<string, Guid> _cusips;
        private ILookup<string, Guid> _issuerNumbers;

        public static async Task<Claims> Read(
            EquityIssuerRepository issuers,
            IReadOnlyCollection<EquityDirectoryListingInput> inputs,
            CancellationToken token
        )
        {
            var legalEntities = inputs
                .Select(input => input.LegalEntityIdentifier)
                .OfType<string>()
                .Distinct()
                .ToList();
            var isins = inputs
                .SelectMany(EquityDirectoryIdentityImporter.RelatedIsins)
                .Distinct()
                .ToList();
            var cusips = EquityDirectoryIdentityImporter.EmbeddedCusips(isins);
            var issuerNumbers = inputs
                .Select(input => InternationalSecurityIdentifiers.CusipIssuerNumber(input.Isin))
                .OfType<string>()
                .Distinct()
                .ToList();
            return new Claims
            {
                _legalEntities = (
                    await issuers
                        .GetIssuerRows()
                        .Where(row => legalEntities.Contains(row.LegalEntityIdentifier))
                        .Select(row => new { row.LegalEntityIdentifier, row.Id })
                        .ToListAsync(token)
                ).ToLookup(row => row.LegalEntityIdentifier, row => row.Id),
                _isins = (
                    await issuers
                        .GetSecurities()
                        .Where(row => isins.Contains(row.Isin))
                        .Select(row => new { row.Isin, row.EquityIssuerId })
                        .ToListAsync(token)
                ).ToLookup(row => row.Isin, row => row.EquityIssuerId),
                _cusips = (
                    await issuers
                        .GetSecurities()
                        .Where(row =>
                            cusips.Contains(row.Cusip)
                            && row.Listings.Any(listing =>
                                listing.Active && listing.MarketCountryCode == "US"
                            )
                        )
                        .Select(row => new { row.Cusip, row.EquityIssuerId })
                        .ToListAsync(token)
                ).ToLookup(row => row.Cusip, row => row.EquityIssuerId),
                _issuerNumbers = (
                    await issuers
                        .GetSecurities()
                        .Where(row =>
                            issuerNumbers.Any(number => row.Isin.StartsWith(number))
                            && row.Listings.Any(listing => listing.Active)
                        )
                        .Select(row => new { row.Isin, row.EquityIssuerId })
                        .ToListAsync(token)
                ).ToLookup(
                    row =>
                        InternationalSecurityIdentifiers.CusipIssuerNumber(row.Isin)
                        ?? string.Empty,
                    row => row.EquityIssuerId
                ),
            };
        }

        public bool Agree(EquityDirectoryListingInput input, Guid issuerId)
        {
            var related = EquityDirectoryIdentityImporter.RelatedIsins(input);
            var holders = related.SelectMany(isin => _isins[isin]);
            if (input.LegalEntityIdentifier != null)
                holders = holders
                    .Concat(_legalEntities[input.LegalEntityIdentifier])
                    .Concat(
                        EquityDirectoryIdentityImporter
                            .EmbeddedCusips(related)
                            .SelectMany(cusip => _cusips[cusip])
                    );
            if (InternationalSecurityIdentifiers.CusipIssuerNumber(input.Isin) is { } number)
                holders = holders.Concat(_issuerNumbers[number]);
            return holders.All(holder => holder == issuerId);
        }
    }
}
