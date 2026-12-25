using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

[Service]
public class EquityDirectorySnapshotManager(IServiceScopeFactory scopeFactory)
{
    public virtual async Task<Guid> Reconcile(
        EquityDirectorySnapshotInput input,
        CancellationToken token = default
    )
    {
        if (
            string.IsNullOrWhiteSpace(input.Source)
            || string.IsNullOrWhiteSpace(input.EvidenceSource)
            || string.IsNullOrWhiteSpace(input.SourceRecordKey)
            || string.IsNullOrWhiteSpace(input.PayloadJson)
            || input.ObservedAt == default
            || input.ObservedAt.Kind != DateTimeKind.Utc
            || string.IsNullOrWhiteSpace(input.MarketCountryCode)
            || input.MarketIdentifierCodes.Count == 0
            || !EquityDirectorySnapshotIdentity.ValidListings(input)
        )
            throw new InvalidDataException(
                "A complete, unambiguous directory snapshot is required."
            );
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var evidence =
            scope.ServiceProvider.GetRequiredService<EquityDirectorySourceRecordRepository>();
        await using var transaction = await issuers.BeginDirectoryIdentityWrite(token);
        if (transaction == null)
            throw new InvalidOperationException(
                "Directory reconciliation requires an independent relational transaction."
            );
        // An empty capture withdraws every listed line of its half on the market's venues that no other source's
        // identifier lists, while a source keyed on its own listing identifiers withdraws only its own claims; its
        // empty capture is refused.
        if (
            input.Listings.Count == 0
            && await issuers
                .GetListingIdentifiers()
                .AnyAsync(row => row.Source == input.Source, token)
        )
            throw new InvalidDataException(
                "A source keyed on its own listing identifiers cannot prove its market lists none."
            );
        var state = await evidence
            .GetSnapshotStates()
            .SingleOrDefaultAsync(
                row => row.Source == input.Source && row.SourceRecordKey == input.SourceRecordKey,
                token
            );
        if (state != null && state.ObservedAt > input.ObservedAt)
            throw new InvalidDataException("A newer directory snapshot is already current.");
        var recordId = await evidence.Append(
            input.EvidenceSource,
            input.SourceRecordKey,
            input.PayloadJson,
            token
        );
        if (
            state != null
            && state.ObservedAt == input.ObservedAt
            && state.SourceRecordId != recordId
        )
            throw new InvalidDataException("Equal-time directory snapshots disagree.");
        var current = input
            .Listings.Select(row => (row.Isin, row.MarketIdentifierCode, row.Ticker))
            .ToHashSet();
        var existing = await listings
            .GetAll()
            .Where(row =>
                row.Active
                && row.IsDirectoryListed
                && row.MarketCountryCode == input.MarketCountryCode
                && input.MarketIdentifierCodes.Contains(row.MarketIdentifierCode)
                // Only the share half admits second lines, so it ends one whose security is later classified as a product.
                && (
                    !row.IsSecondLine
                    && (
                        row.Security.SecurityType == EquitySecurityKind.ExchangeTradedFund
                        || row.Security.SecurityType == EquitySecurityKind.ExchangeTradedNote
                    )
                ) == input.ExchangeTradedProducts
            )
            .Include(row => row.Security)
            .ToListAsync(token);
        var retained = EquityDirectorySnapshotIdentity.UsesSourceIdentifiers(input)
            ? await EquityDirectorySnapshotIdentity.CurrentSourceListings(
                input,
                issuers,
                existing,
                token
            )
            : null;
        // An empty capture speaks for its own source only: a line another source's identifier still lists stays, or
        // one source's proof that it lists nothing would unlist every other source's lines on the venue.
        var listedElsewhere =
            input.Listings.Count == 0
                ? (
                    await issuers
                        .GetListingIdentifiers()
                        .Where(row => row.Source != input.Source && row.IsDirectoryListed)
                        .Select(row => row.EquityListingId)
                        .ToListAsync(token)
                ).ToHashSet()
                : [];
        var unanchored = await UnanchoredSecondLines(issuers, existing, input, token);
        var withdrawn = new List<Guid>();
        foreach (var listing in existing)
        {
            var stands = !unanchored.Contains(listing.Id);
            if (stands && listedElsewhere.Contains(listing.Id))
                continue;
            if (
                stands
                && (
                    retained != null
                        ? retained.Contains(listing.Id)
                        : current.Contains(
                            (listing.Security.Isin, listing.MarketIdentifierCode, listing.Ticker)
                        )
                )
            )
                continue;
            // Absence withdraws current capture eligibility; it supplies no effective delisting date.
            listing.Active = false;
            listing.IsDirectoryListed = false;
            withdrawn.Add(listing.Id);
        }
        await RepresentWithdrawnPresentations(
            issuers,
            withdrawn,
            input.ExtendedSessionMarketIdentifierCodes,
            input.MarketCurrencies,
            token
        );
        if (state == null)
        {
            state = new EquityDirectorySnapshotState
            {
                Source = input.Source,
                SourceRecordKey = input.SourceRecordKey,
            };
            evidence.AddSnapshotState(state);
        }
        state.SourceRecordId = recordId;
        state.ObservedAt = input.ObservedAt;
        await issuers.SaveChanges();
        await transaction.CommitAsync(token);
        return recordId;
    }

    // The market's second lines that lost what admitted them: the ISIN they were admitted under, a code on the market's
    // list, or the line of another market that holds their share. A line the company requested later still ends with its ISIN.
    private static async Task<HashSet<Guid>> UnanchoredSecondLines(
        EquityIssuerRepository issuers,
        IEnumerable<EquityListing> existing,
        EquityDirectorySnapshotInput input,
        CancellationToken token
    )
    {
        var seconds = existing
            .Where(listing => listing.IsSecondLine || listing.SecondLineIsin != null)
            .ToList();
        if (seconds.Count == 0)
            return [];
        var securityIds = seconds.Select(listing => listing.EquitySecurityId).Distinct().ToList();
        var anchored = (
            await issuers
                .GetSecondLineAnchors(input.MarketIdentifierCodes)
                .Where(security => securityIds.Contains(security.Id))
                .Select(security => security.Id)
                .ToListAsync(token)
        ).ToHashSet();
        return seconds
            .Where(listing =>
                listing.SecondLineIsin == null
                || listing.SecondLineIsin != listing.Security.Isin
                || listing.IsSecondLine
                    && (
                        !input.SecondLineMarketIdentifierCodes.Contains(
                            listing.MarketIdentifierCode,
                            StringComparer.Ordinal
                        ) || !anchored.Contains(listing.EquitySecurityId)
                    )
            )
            .Select(listing => listing.Id)
            .ToHashSet();
    }

    /// <summary>
    /// Withdraws exactly one named line on evidence that speaks of it alone, for a market whose directory cannot be
    /// captured. The line ends as an absence from a capture ends it, undated, so the next capture that states it finds
    /// the same line and its history. Returns false, storing nothing, when no such line is listed.
    /// </summary>
    public virtual Task<bool> Withdraw(
        EquityDirectoryWithdrawalInput input,
        CancellationToken token = default
    ) => Withdraw(input, null, token);

    public Task<bool> WithdrawRegisterClaim(
        EquityDirectoryWithdrawalInput input,
        Func<IServiceProvider, CancellationToken, Task<DateOnly?>> rereadEnd,
        CancellationToken token = default
    ) => Withdraw(input, rereadEnd ?? throw new ArgumentNullException(nameof(rereadEnd)), token);

    private async Task<bool> Withdraw(
        EquityDirectoryWithdrawalInput input,
        Func<IServiceProvider, CancellationToken, Task<DateOnly?>> rereadEnd,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(input);
        if (
            string.IsNullOrWhiteSpace(input.Source)
            || string.IsNullOrWhiteSpace(input.SourceRecordKey)
            || string.IsNullOrWhiteSpace(input.PayloadJson)
            || string.IsNullOrWhiteSpace(input.MarketCountryCode)
            || string.IsNullOrWhiteSpace(input.MarketIdentifierCode)
            || string.IsNullOrWhiteSpace(input.Ticker)
            || (rereadEnd != null) != input.EffectiveEnd.HasValue
            || input.EffectiveEnd.HasValue != !string.IsNullOrWhiteSpace(input.ListingIdentifier)
            || !InternationalSecurityIdentifiers.IsValidIsin(input.Isin)
        )
            throw new InvalidDataException("A withdrawal must name one line and its evidence.");
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var evidence =
            scope.ServiceProvider.GetRequiredService<EquityDirectorySourceRecordRepository>();
        await using var transaction = await issuers.BeginDirectoryIdentityWrite(token);
        if (transaction == null)
            throw new InvalidOperationException(
                "A directory withdrawal requires an independent relational transaction."
            );
        var candidates = listings
            .GetAll()
            .Where(row =>
                row.MarketCountryCode == input.MarketCountryCode
                && row.MarketIdentifierCode == input.MarketIdentifierCode
                && row.Ticker == input.Ticker
                && row.Security.Isin == input.Isin
            );
        // A suspended ticker can already have a new owner. Its old line still carries the register claim.
        candidates =
            rereadEnd == null
                ? candidates.Where(row => row.Active && row.IsDirectoryListed)
                : candidates.Where(row =>
                    row.DelistedOn == null
                    && !row.IsSecondLine
                    && row.SourceIdentifiers.Any(claim =>
                        claim.IsDirectoryListed
                        && claim.Source == input.Source
                        && claim.Identifier == input.ListingIdentifier
                    )
                );
        var listing = await candidates.SingleOrDefaultAsync(token);
        if (listing == null)
            return false;
        if (rereadEnd != null)
        {
            if (await rereadEnd(scope.ServiceProvider, token) != input.EffectiveEnd)
                return false;
            var claim = listing.SourceIdentifiers.SingleOrDefault(row =>
                row.Source == input.Source && row.Identifier == input.ListingIdentifier
            );
            if (claim is not { IsDirectoryListed: true })
                return false;
            claim.IsDirectoryListed = false;
            if (listing.SourceIdentifiers.Any(row => row.IsDirectoryListed))
            {
                await evidence.Append(
                    input.Source,
                    input.SourceRecordKey,
                    input.PayloadJson,
                    token
                );
                await issuers.SaveChanges();
                await transaction.CommitAsync(token);
                return true;
            }
            listing.DelistedOn = input.EffectiveEnd;
        }
        await evidence.Append(input.Source, input.SourceRecordKey, input.PayloadJson, token);
        listing.Active = false;
        listing.IsDirectoryListed = false;
        await RepresentWithdrawnPresentations(
            issuers,
            [listing.Id],
            input.ExtendedSessionMarketIdentifierCodes,
            input.MarketCurrencies,
            token
        );
        await issuers.SaveChanges();
        await transaction.CommitAsync(token);
        return true;
    }

    // A company whose presented line was withdrawn here moves to another line that can present it, or the live
    // directory would drop it. The withdrawal is not saved yet, so the rule reads the tracked graph, never the database.
    internal static async Task RepresentWithdrawnPresentations(
        EquityIssuerRepository issuers,
        IReadOnlyCollection<Guid> withdrawn,
        IReadOnlyCollection<string> extendedSessionCodes,
        IReadOnlyDictionary<string, string> marketCurrencies,
        CancellationToken token
    )
    {
        if (withdrawn.Count == 0)
            return;
        var issuerIds = await issuers
            .GetAll()
            .Where(issuer =>
                issuer.Presentation != null
                && withdrawn.Contains(issuer.Presentation.EquityListingId)
            )
            .Select(issuer => issuer.Id)
            .ToListAsync(token);
        if (issuerIds.Count == 0)
            return;
        await issuers.LockIssuersForNoKeyUpdate(issuerIds, token);
        EquityPresentationRule.Apply(
            await issuers.GetByIds(issuerIds).ToListAsync(token),
            extendedSessionCodes,
            marketCurrencies
        );
    }
}
