using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

internal static class EquityDirectoryIssuerDisagreement
{
    // The marker points to the exact admission of this listing. Earlier listings never acquire one from a recheck.
    internal static Task<Guid> Record(
        EquityDirectorySourceRecordRepository evidence,
        EquityListing listing,
        EquityDirectoryListingInput input,
        Guid admissionRecordId,
        CancellationToken token
    ) =>
        evidence.Append(
            input.Source,
            Key(listing, "admission"),
            JsonSerializer.Serialize(
                new
                {
                    admissionRecordId,
                    input.SourceUrl,
                    input.LegalEntityIdentifier,
                }
            ),
            token
        );

    internal static async Task CheckExisting(
        EquityDirectorySourceRecordRepository evidence,
        EquityListing listing,
        EquityDirectoryListingInput input,
        CancellationToken token
    )
    {
        if (await Has(evidence, listing, input.Source, "withdrawal", token))
            throw new InvalidDataException(
                "The issuer of this withdrawn share awaits reconciliation."
            );
        if (
            input.ProvisionalIssuer
            && !await Has(evidence, listing, input.Source, "admission", token)
        )
            throw new InvalidDataException(
                "Issuer disagreement cannot revise an existing listing."
            );
    }

    // Called inside the identity transaction on a conflict. An independent venue claim keeps its listing and issuer.
    internal static async Task<bool> Withdraw(
        EquityIssuerRepository issuers,
        EquityListingRepository listings,
        EquityDirectorySourceRecordRepository evidence,
        EquityDirectoryListingInput input,
        CancellationToken token
    )
    {
        var listing = await listings
            .GetAll()
            .SingleOrDefaultAsync(
                row =>
                    row.Active
                    && row.IsDirectoryListed
                    && row.MarketCountryCode == input.MarketCountryCode
                    && row.MarketIdentifierCode == input.MarketIdentifierCode
                    && row.Ticker == input.Ticker
                    && row.IdentitySourceUrl == input.SourceUrl
                    && row.Security.Isin == input.Isin
                    && row.Security.Issuer.LegalEntityIdentifier != null
                    && row.Security.Issuer.LegalEntityIdentifier != input.LegalEntityIdentifier,
                token
            );
        if (listing == null || !await Has(evidence, listing, input.Source, "admission", token))
            return false;

        var claims = await issuers
            .GetListingIdentifiers()
            .Where(row => row.EquityListingId == listing.Id && row.IsDirectoryListed)
            .ToListAsync(token);
        if (claims.Any(claim => claim.Source != input.Source))
            return false;
        foreach (var claim in claims)
            claim.IsDirectoryListed = false;

        var consensusRecordId = await evidence.Append(
            input.Source,
            input.SourceUrl,
            input.PayloadJson,
            token
        );
        await evidence.Append(
            input.Source,
            Key(listing, "withdrawal"),
            JsonSerializer.Serialize(new { consensusRecordId, input.LegalEntityIdentifier }),
            token
        );
        listing.Active = false;
        listing.IsDirectoryListed = false;
        await EquityDirectorySnapshotManager.RepresentWithdrawnPresentations(
            issuers,
            [listing.Id],
            input.ExtendedSessionMarketIdentifierCodes,
            input.MarketCurrencies,
            token
        );
        await issuers.SaveChanges();
        return true;
    }

    private static Task<bool> Has(
        EquityDirectorySourceRecordRepository evidence,
        EquityListing listing,
        string source,
        string stage,
        CancellationToken token
    )
    {
        var key = Key(listing, stage);
        return evidence
            .GetAll()
            .AnyAsync(row => row.Source == source && row.SourceRecordKey == key, token);
    }

    private static string Key(EquityListing listing, string stage) =>
        $"issuer-disagreement:{listing.Id:N}:{stage}";
}
