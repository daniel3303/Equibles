using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

internal sealed class EquityDirectoryInstrumentIdentity(
    EquityDirectoryListingInput input,
    EquitySecuritySourceIdentifier securityIdentifier,
    EquityListingSourceIdentifier listingIdentifier,
    EquitySecurity proven
)
{
    public IEnumerable<Guid> IssuerIds
    {
        get
        {
            if (securityIdentifier != null)
                yield return securityIdentifier.Security.EquityIssuerId;
            if (listingIdentifier != null)
                yield return listingIdentifier.Listing.Security.EquityIssuerId;
            if (proven != null)
                yield return proven.EquityIssuerId;
        }
    }

    public static async Task<EquityDirectoryInstrumentIdentity> Read(
        EquityIssuerRepository repository,
        EquityDirectoryListingInput input,
        CancellationToken token
    )
    {
        var proven = input.ProvenSecurityId is not { } provenId
            ? null
            : await repository
                .GetSecurities()
                .SingleOrDefaultAsync(row => row.Id == provenId, token)
                ?? throw new InvalidDataException(
                    "The security the source proved this share to be no longer exists."
                );
        if (input.SourceSecurityIdentifier == null)
            return new(input, null, null, proven);
        var security = await repository
            .GetSecurityIdentifiers()
            .Include(row => row.Security)
            .SingleOrDefaultAsync(
                row =>
                    row.Source == input.Source && row.Identifier == input.SourceSecurityIdentifier,
                token
            );
        var listing = await repository
            .GetListingIdentifiers()
            .Include(row => row.Listing)
                .ThenInclude(row => row.Security)
            .SingleOrDefaultAsync(
                row =>
                    row.Source == input.Source && row.Identifier == input.SourceListingIdentifier,
                token
            );
        return new(input, security, listing, proven);
    }

    public EquitySecurity Security(EquityIssuer issuer)
    {
        var byIsin =
            input.Isin == null
                ? null
                : issuer.Securities.SingleOrDefault(row => row.Isin == input.Isin);
        var security = securityIdentifier?.Security ?? proven ?? byIsin;
        if (security != null && ConflictsWithSecurity(security, byIsin, issuer.Id))
            throw new InvalidDataException(
                "Directory security identifiers conflict with the recorded instrument."
            );
        if (security == null)
        {
            security = new EquitySecurity { Issuer = issuer, IdentitySourceUrl = input.SourceUrl };
            issuer.Securities.Add(security);
        }
        if (input.SecurityType.HasValue)
        {
            if (
                security.SecurityType != EquitySecurityKind.Unknown
                && security.SecurityType != input.SecurityType.Value
            )
                throw new InvalidDataException(
                    "Directory security type conflicts with the recorded instrument."
                );
            security.SecurityType = input.SecurityType.Value;
        }
        if (
            input.ExpectedSupersededIsin != null
            && (
                securityIdentifier?.Security != security
                || security.Isin != input.Isin && !Reissued(security)
            )
        )
            throw new InvalidDataException(
                "The register claim no longer holds the share it replaces."
            );
        if (Reissued(security))
            security.Isin = input.Isin;
        else
            security.Isin ??= input.Isin;
        return security;
    }

    // Both state a quotation unit and the two differ.
    internal static bool QuotedInAnotherUnit(
        EquityListing listing,
        EquityDirectoryListingInput input
    ) =>
        listing.TradingCurrency != null
            && input.TradingCurrency != null
            && listing.TradingCurrency != input.TradingCurrency
        || listing.QuoteUnitMultiplier != null
            && input.QuoteUnitMultiplier != null
            && listing.QuoteUnitMultiplier != input.QuoteUnitMultiplier;

    public EquityListing Listing(EquitySecurity security)
    {
        if (listingIdentifier != null)
        {
            var bound = listingIdentifier.Listing;
            if (
                bound.EquitySecurityId != security.Id
                || bound.MarketIdentifierCode != input.MarketIdentifierCode
                || bound.DelistedOn != null
            )
                throw new InvalidDataException(
                    "Directory listing identifier conflicts with its security or venue history."
                );
            return bound;
        }
        var candidates = security
            .Listings.Where(row => row.MarketIdentifierCode == input.MarketIdentifierCode)
            .Where(row =>
                input.DelistedOn is { } delistedOn
                    // A retired line is the venue's one line of the share not yet delisted otherwise.
                    ? row.Active || row.DelistedOn == null || row.DelistedOn == delistedOn
                    : row.Active
                        || (input.DirectorySnapshotId.HasValue || input.RejoinsWithdrawnLine)
                            && row.DelistedOn == null
            )
            .Where(row => input.SourceListingIdentifier == null || row.Ticker == input.Ticker)
            // A line the venue quotes in another unit is another line: prices in two units never share one history.
            .Where(row => !QuotedInAnotherUnit(row, input))
            .ToList();
        if (candidates.Count > 1)
            throw new InvalidDataException(
                "Directory security has multiple eligible listing identities on this venue."
            );
        return candidates.SingleOrDefault();
    }

    private bool ConflictsWithSecurity(
        EquitySecurity security,
        EquitySecurity byIsin,
        Guid issuerId
    )
    {
        if (security.EquityIssuerId != issuerId)
            return true;
        if (byIsin != null && byIsin.Id != security.Id)
            return true;
        if (proven != null && proven.Id != security.Id)
            return true;
        // A proven share recorded without an ISIN takes a stated one only when nothing recorded can contradict it: the
        // share records no CUSIP either, or the ISIN embeds its CUSIP.
        if (
            proven != null
            && security.Isin == null
            && security.Cusip != null
            && input.Isin != null
            && !EmbedsCusip(security)
        )
            return true;
        return security.Isin != null
            && input.Isin != null
            && security.Isin != input.Isin
            && !Reissued(security);
    }

    // ISO 6166 embeds the national CUSIP only in US and CA ISINs.
    private bool EmbedsCusip(EquitySecurity security) =>
        (
            input.Isin.StartsWith("US", StringComparison.Ordinal)
            || input.Isin.StartsWith("CA", StringComparison.Ordinal)
        )
        && input.Isin.Substring(2, 9) == security.Cusip;

    // Only a security bound to this venue code may take the code's reissued ISIN: one under the same issuer number, or
    // one the source itself proved replaced the recorded number.
    private bool Reissued(EquitySecurity security)
    {
        if (securityIdentifier?.Security != security)
            return false;
        if (input.ExpectedSupersededIsin != null)
            return security.Isin == input.ExpectedSupersededIsin
                && listingIdentifier?.Listing.Security == security
                && !listingIdentifier.Listing.SourceIdentifiers.Any(claim =>
                    claim.IsDirectoryListed && claim.Source != input.Source
                )
                && !security.Listings.Any(row =>
                    row.Active && row.Id != listingIdentifier.Listing.Id
                );
        return EquityDirectoryIsinReissue.Proves(security.Isin, input.Isin)
            || input.IsinSupersedesRecorded
                && security.Isin != null
                && input.Isin != null
                && security.Isin != input.Isin;
    }

    public void Bind(EquityIssuerRepository repository, EquityListing listing, Guid recordId)
    {
        if (input.SourceSecurityIdentifier == null)
            return;
        if (securityIdentifier == null)
            repository.AddSecurityIdentifier(
                new EquitySecuritySourceIdentifier
                {
                    Security = listing.Security,
                    Source = input.Source,
                    Identifier = input.SourceSecurityIdentifier,
                    SourceRecordId = recordId,
                }
            );
        if (listingIdentifier != null)
            listingIdentifier.IsDirectoryListed = true;
        if (listingIdentifier == null)
            repository.AddListingIdentifier(
                new EquityListingSourceIdentifier
                {
                    Listing = listing,
                    IsDirectoryListed = true,
                    Source = input.Source,
                    Identifier = input.SourceListingIdentifier,
                    SourceRecordId = recordId,
                }
            );
    }
}
