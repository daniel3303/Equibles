using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

internal static class EquityDirectorySnapshotIdentity
{
    internal static bool UsesSourceIdentifiers(EquityDirectorySnapshotInput input) =>
        input.Listings.Any(row =>
            row.SourceSecurityIdentifier != null || row.SourceListingIdentifier != null
        );

    // The product half of a venue, the same split the manager's withdrawal query states.
    internal static bool IsProduct(EquitySecurityKind? kind) =>
        kind is EquitySecurityKind.ExchangeTradedFund or EquitySecurityKind.ExchangeTradedNote;

    internal static bool ValidListings(EquityDirectorySnapshotInput input)
    {
        if (input.Listings.Count == 0)
            return input.ProvesNoListing;
        if (
            input.Listings.Any(row =>
                string.IsNullOrWhiteSpace(row.Ticker)
                || !input.MarketIdentifierCodes.Contains(row.MarketIdentifierCode)
            )
        )
            return false;
        if (
            input.Listings.DistinctBy(row => (row.MarketIdentifierCode, row.Ticker)).Count()
            != input.Listings.Count
        )
            return false;
        if (!UsesSourceIdentifiers(input))
            return input.Listings.All(row => !string.IsNullOrWhiteSpace(row.Isin))
                && input.Listings.DistinctBy(row => (row.Isin, row.MarketIdentifierCode)).Count()
                    == input.Listings.Count;
        return input.Listings.All(row =>
                ValidIdentifier(row.SourceSecurityIdentifier)
                && ValidIdentifier(row.SourceListingIdentifier)
                && row.TradingCurrency is { Length: 3 }
            )
            && input.Listings.DistinctBy(row => row.SourceListingIdentifier).Count()
                == input.Listings.Count;
    }

    internal static async Task<HashSet<Guid>> CurrentSourceListings(
        EquityDirectorySnapshotInput input,
        EquityIssuerRepository issuers,
        IReadOnlyList<EquityListing> existing,
        CancellationToken token
    )
    {
        var bindings = await issuers
            .GetListingIdentifiers()
            .Where(row => row.Source == input.Source)
            .Include(row => row.Listing)
                .ThenInclude(row => row.Security)
            .ToDictionaryAsync(row => row.Identifier, token);
        var securities = await issuers
            .GetSecurityIdentifiers()
            .Where(row => row.Source == input.Source)
            .Select(row => new
            {
                row.Identifier,
                row.EquitySecurityId,
                row.Security.Isin,
            })
            .ToDictionaryAsync(row => row.Identifier, token);
        var statedIsins = input
            .Listings.Where(row => row.Isin != null)
            .Select(row => row.Isin)
            .Distinct()
            .ToArray();
        var isinIdentities = await issuers
            .GetSecurities()
            .Where(row => statedIsins.Contains(row.Isin))
            .Select(row => new { row.Isin, row.Id })
            .ToDictionaryAsync(row => row.Isin, token);
        var retained = new HashSet<Guid>();
        var present = new HashSet<string>(StringComparer.Ordinal);
        var conflicted = new HashSet<Guid>();
        foreach (var row in input.Listings)
        {
            present.Add(row.SourceListingIdentifier);
            var isinConflict =
                securities.TryGetValue(row.SourceSecurityIdentifier, out var boundSecurity)
                && row.Isin != null
                && (
                    boundSecurity.Isin != null
                        && row.Isin != boundSecurity.Isin
                        && !EquityDirectoryIsinReissue.Proves(boundSecurity.Isin, row.Isin)
                    || isinIdentities.TryGetValue(row.Isin, out var byIsin)
                        && byIsin.Id != boundSecurity.EquitySecurityId
                );
            bindings.TryGetValue(row.SourceListingIdentifier, out var binding);
            var listing = binding?.Listing;
            if (
                listing != null
                && (
                    !securities.TryGetValue(row.SourceSecurityIdentifier, out var security)
                    || security.EquitySecurityId != listing.EquitySecurityId
                )
            )
                throw new InvalidDataException(
                    "Directory snapshot conflicts with its instrument identifiers."
                );
            if (
                listing != null
                && (!MatchesInstrument(row, listing, isinConflict) || listing.DelistedOn != null)
            )
                throw new InvalidDataException(
                    "Directory snapshot conflicts with its instrument quotation identity."
                );
            if (isinConflict)
            {
                // A venue reissues an ISIN under a stable code on routine corporate actions. That row's own import
                // refuses it; the security it claims keeps its listings as they are, and the rest of the market applies.
                conflicted.Add(boundSecurity.EquitySecurityId);
                continue;
            }
            if (listing == null)
                continue;
            // A rename is applied by the subsequent row import, preserving the listing's stable identity.
            if (row.Ticker == listing.Ticker)
                retained.Add(listing.Id);
        }
        // A share capture and a product capture of one source each state only their own half of the venue, as the
        // manager withdraws only that half's absentees; rewriting the other half's flags would unlist every line it states.
        foreach (
            var binding in bindings.Values.Where(binding =>
                binding.Listing.MarketCountryCode == input.MarketCountryCode
                && input.MarketIdentifierCodes.Contains(binding.Listing.MarketIdentifierCode)
                && IsProduct(binding.Listing.Security.SecurityType) == input.ExchangeTradedProducts
            )
        )
        {
            if (conflicted.Contains(binding.Listing.EquitySecurityId))
                retained.Add(binding.EquityListingId);
            else
                binding.IsDirectoryListed = present.Contains(binding.Identifier);
        }
        var independentlyListed = await issuers
            .GetListingIdentifiers()
            .Where(row => row.Source != input.Source && row.IsDirectoryListed)
            .Select(row => row.EquityListingId)
            .ToListAsync(token);
        retained.UnionWith(independentlyListed);
        // Identities never owned by this source remain outside its withdrawal authority.
        var owned = bindings.Values.Select(row => row.EquityListingId).ToHashSet();
        retained.UnionWith(existing.Where(row => !owned.Contains(row.Id)).Select(row => row.Id));
        return retained;
    }

    // A row whose ISIN conflicts is refused by its own import, so only its venue and currency must still match here.
    private static bool MatchesInstrument(
        EquityDirectoryListingKey row,
        EquityListing listing,
        bool isinConflict
    ) =>
        row.MarketIdentifierCode == listing.MarketIdentifierCode
        && row.TradingCurrency == listing.TradingCurrency
        && (
            isinConflict
            || row.Isin == null
            || listing.Security.Isin == null
            || row.Isin == listing.Security.Isin
            || EquityDirectoryIsinReissue.Proves(listing.Security.Isin, row.Isin)
        );

    private static bool ValidIdentifier(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && value == value.Trim();
}
