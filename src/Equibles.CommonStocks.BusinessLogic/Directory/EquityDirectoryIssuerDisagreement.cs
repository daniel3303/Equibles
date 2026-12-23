using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

internal static class EquityDirectoryIssuerDisagreement
{
    // These records are keyed by the share number both authorities state. The payload retains the
    // exact listing and evidence IDs, which survive changes of source, address, ticker and market segment.
    internal const string AdmissionSource = "firds-provisional-issuer";
    internal const string WithdrawalSource = "firds-provisional-issuer-withdrawal";

    internal sealed record Admission(
        Guid ListingId,
        Guid RecordId,
        string LegalEntityIdentifier,
        string DirectorySource
    );

    internal static async Task<Admission> Read(
        EquityDirectorySourceRecordRepository evidence,
        string isin,
        CancellationToken token
    )
    {
        if (isin == null)
            return null;
        var payload = await evidence
            .GetAll()
            .Where(record => record.Source == AdmissionSource && record.SourceRecordKey == isin)
            .Select(record => record.PayloadJson)
            .SingleOrDefaultAsync(token);
        return payload == null ? null : JsonSerializer.Deserialize<Admission>(payload);
    }

    internal static Task<bool> IsWithdrawn(
        EquityDirectorySourceRecordRepository evidence,
        string isin,
        CancellationToken token
    ) =>
        evidence
            .GetAll()
            .AnyAsync(
                record => record.Source == WithdrawalSource && record.SourceRecordKey == isin,
                token
            );

    internal static Task<bool> IsListingWithdrawn(
        EquityDirectorySourceRecordRepository evidence,
        Guid listingId,
        CancellationToken token
    )
    {
        var key = listingId.ToString();
        return IsWithdrawn(evidence, key, token);
    }

    internal static Task<Guid> Record(
        EquityDirectorySourceRecordRepository evidence,
        EquityListing listing,
        EquityDirectoryListingInput input,
        Guid admissionRecordId,
        CancellationToken token
    ) =>
        evidence.Append(
            AdmissionSource,
            input.Isin,
            JsonSerializer.Serialize(
                new Admission(
                    listing.Id,
                    admissionRecordId,
                    input.LegalEntityIdentifier,
                    input.Source
                )
            ),
            token
        );

    internal static async Task Withdraw(
        EquityIssuerRepository issuers,
        EquityListingRepository listings,
        EquityDirectorySourceRecordRepository evidence,
        EquityDirectoryListingInput input,
        Admission admission,
        CancellationToken token
    )
    {
        var listing = await listings
            .GetAll()
            .Include(row => row.Security)
            .SingleAsync(row => row.Id == admission.ListingId, token);
        var consensusRecordId = await evidence.Append(
            input.Source,
            input.SourceUrl,
            input.PayloadJson,
            token
        );
        var withdrawal = JsonSerializer.Serialize(
            new
            {
                ListingId = listing.Id,
                IssuerId = listing.Security.EquityIssuerId,
                Isin = input.Isin,
                AdmissionRecordId = admission.RecordId,
                ConsensusRecordId = consensusRecordId,
                AgreedLei = input.LegalEntityIdentifier,
            }
        );
        await evidence.Append(WithdrawalSource, input.Isin, withdrawal, token);
        // Readers of listing-bound observations use the same event without depending on the security's
        // current ISIN or a JSON predicate. The two indexed keys are committed together.
        await evidence.Append(WithdrawalSource, listing.Id.ToString(), withdrawal, token);
        // The withdrawal revokes the evidence claim. Only a current independently bound claim can
        // keep the listing active. Neither the listing nor any of its stored observations moves.
        if (
            !await issuers
                .GetListingIdentifiers()
                .AnyAsync(row => row.EquityListingId == listing.Id && row.IsDirectoryListed, token)
        )
        {
            listing.Active = false;
            listing.IsDirectoryListed = false;
            await EquityDirectorySnapshotManager.RepresentWithdrawnPresentations(
                issuers,
                [listing.Id],
                input.ExtendedSessionMarketIdentifierCodes,
                input.MarketCurrencies,
                token
            );
        }
        await issuers.SaveChanges();
    }
}
