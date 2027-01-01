using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Identity;
using Equibles.EquityMarkets.Data.Catalog;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

[Service]
public class EquityDirectoryIdentityImporter(IServiceScopeFactory scopeFactory)
{
    /// <summary>
    /// The rows of one pass whose import would store nothing new, each with the issuer it is stored under; a pass skips
    /// them. Pass every row: one changed line of a company keeps all its lines in the import, because they share its name
    /// and the listing it is presented by.
    /// </summary>
    public virtual Task<IReadOnlyDictionary<EquityDirectoryListingInput, Guid>> ReadUnchanged(
        IReadOnlyCollection<EquityDirectoryListingInput> inputs,
        CancellationToken cancellationToken = default
    ) => new EquityDirectoryUnchangedRows(scopeFactory).Read(inputs, cancellationToken);

    public virtual async Task<Guid> ImportListing(
        EquityDirectoryListingInput input,
        CancellationToken cancellationToken = default
    )
    {
        EquityDirectoryListingInputValidator.Validate(input);
        // Failed identity writes discard their complete tracked graph; no later save can leak it.
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var evidence =
            scope.ServiceProvider.GetRequiredService<EquityDirectorySourceRecordRepository>();
        await using var transaction = await issuers.BeginDirectoryIdentityWrite(cancellationToken);
        if (transaction == null)
            throw new InvalidOperationException(
                "Directory imports require an independent relational transaction."
            );
        await RequireCurrentSnapshot(evidence, input, cancellationToken);
        // A second line follows its own directory and anchor. Its row cannot decide a dispute about the home share.
        var admission = input.SecondLine
            ? null
            : await EquityDirectoryIssuerDisagreement.Read(evidence, input.Isin, cancellationToken);
        var reconciles = false;
        var withdrawn =
            admission != null
            && await EquityDirectoryIssuerDisagreement.IsWithdrawn(
                evidence,
                input.Isin,
                cancellationToken
            );
        if (withdrawn)
        {
            if (input.ProvisionalIssuer)
                throw new InvalidDataException(
                    "The issuer of this withdrawn share awaits reconciliation."
                );
            if (
                !await EquityDirectoryIssuerDisagreement.IsReconciled(
                    evidence,
                    input.Isin,
                    cancellationToken
                )
            )
            {
                await EquityDirectoryIssuerDisagreement.ReleaseWithdrawnSecurity(
                    issuers,
                    listings,
                    input,
                    admission,
                    cancellationToken
                );
                reconciles = true;
            }
        }
        else if (admission != null)
        {
            if (
                input.ConfirmedIssuerByBothSources
                && input.LegalEntityIdentifier != admission.LegalEntityIdentifier
            )
            {
                await EquityDirectoryIssuerDisagreement.Withdraw(
                    issuers,
                    listings,
                    evidence,
                    input,
                    admission,
                    cancellationToken
                );
                await transaction.CommitAsync(cancellationToken);
                throw new InvalidDataException(
                    "A contradicting agreement withdrew the provisional issuer claim."
                );
            }
            if (
                input.ProvisionalIssuer
                && input.Source == admission.DirectorySource
                && input.LegalEntityIdentifier == admission.LegalEntityIdentifier
                && await listings
                    .GetAll()
                    .AnyAsync(
                        row =>
                            row.Id == admission.ListingId
                            && row.Active
                            && row.IsDirectoryListed
                            && !row.IsSecondLine
                            && row.MarketIdentifierCode == input.MarketIdentifierCode
                            && row.Ticker == input.Ticker,
                        cancellationToken
                    )
            )
                return admission.ListingId;
            if (
                input.ProvisionalIssuer
                || !input.ConfirmedIssuerByBothSources
                    && (
                        input.SourceListingIdentifier == null
                        || input.Source == admission.DirectorySource
                    )
            )
                throw new InvalidDataException(
                    "The provisional issuer requires independent confirmation."
                );
        }
        var sourceIdentifier = await issuers
            .GetSourceIdentifiers()
            .SingleOrDefaultAsync(
                row => row.Source == input.Source && row.Identifier == input.SourceIssuerIdentifier,
                cancellationToken
            );
        var instruments = await EquityDirectoryInstrumentIdentity.Read(
            issuers,
            input,
            cancellationToken
        );
        var resolved = await ResolveIssuer(
            issuers,
            listings,
            evidence,
            input,
            sourceIdentifier,
            instruments,
            cancellationToken
        );
        var issuer = resolved.Issuer;
        var reassignedSourceIdentifier = resolved.ReassignedSourceIdentifier;
        if (issuer == null)
        {
            if (input.SecondLine)
                throw new InvalidDataException("A second line cannot create a company.");
            issuer = new EquityIssuer
            {
                Name = input.IssuerName,
                LegalEntityIdentifier = input.LegalEntityIdentifier,
                IdentitySourceUrl = input.SourceUrl,
            };
            issuers.Add(issuer);
        }
        else
        {
            if (!reassignedSourceIdentifier)
                await issuers.LockIssuerForDirectoryWrite(issuer.Id, cancellationToken);
            if (
                issuer.LegalEntityIdentifier != null
                && input.LegalEntityIdentifier != null
                && issuer.LegalEntityIdentifier != input.LegalEntityIdentifier
            )
                throw new InvalidDataException(
                    "Directory source conflicts with the issuer's legal identity."
                );
            if (input.SecondLine)
                await RequireSecondLineAnchor(issuers, input, cancellationToken);
            else if (!input.ProvisionalIssuer)
            {
                issuer.LegalEntityIdentifier ??= input.LegalEntityIdentifier;
                issuer.Name = Name(issuer, input);
            }
        }
        // A provisional claim or second line leaves the company's names and aliases as they are.
        if (!input.ProvisionalIssuer && !input.SecondLine)
            issuer.NameAliases = NameAliases(issuer, input);
        var security = instruments.Security(issuer);
        var listing = instruments.Listing(security);
        if (
            input.SecondLine
            && listing != null
            && (
                listing is { Active: true, IsSecondLine: false }
                || issuer.Presentation?.EquityListingId == listing.Id
            )
        )
            throw new InvalidDataException(
                "The share is already listed on this venue by a line that is no second line."
            );
        var registerLed = input.Source == EquityMarketCatalog.RegisterDirectorySource;
        var market = registerLed
            ? EquityMarketCatalog.ByMarketIdentifierCode(input.MarketIdentifierCode)
            : null;
        IReadOnlyList<string> symbolVenues =
            market?.MarketIdentifierCodes ?? [input.MarketIdentifierCode];
        // A second line belongs to the directory that states it: no register claim takes, moves or reopens one, or opens a
        // line beside a live one.
        if (
            registerLed
            && (
                listing is { IsSecondLine: true }
                || listing == null
                    && security.Listings.Any(row =>
                        row.Active && symbolVenues.Contains(row.MarketIdentifierCode)
                    )
                || listing != null
                    && listing.Ticker != input.Ticker
                    && listing.SourceIdentifiers.Any(claim =>
                        claim.IsDirectoryListed && claim.Source != input.Source
                    )
            )
        )
            throw new InvalidDataException(
                "A register claim cannot displace another directory's line."
            );
        var retired = input.DelistedOn.HasValue;
        // The register's terminated record and a live line of the share on the venue disagree: a suspension, a return
        // or a reused code, never a delisting to record.
        if (retired && listing is { Active: true })
            throw new InvalidDataException(
                "A line the register records as terminated is still listed on this venue."
            );
        if (listing != null && input.ProvisionalIssuer)
            throw new InvalidDataException(
                "Issuer disagreement cannot revise an existing listing."
            );
        if (
            listing != null
            && !listing.Active
            && await EquityDirectoryIssuerDisagreement.IsListingWithdrawn(
                evidence,
                listing.Id,
                cancellationToken
            )
        )
            throw new InvalidDataException(
                "The issuer of this withdrawn share awaits reconciliation."
            );
        // A home line is offered the presentation only in the pass that makes it presentable (created, re-admitted or
        // verified), so a company already presented beside its home line is never moved by a later pass.
        var presentable =
            listing != null
            && EquityPresentationRule.IsEligible(
                security,
                listing,
                input.ExtendedSessionMarketIdentifierCodes
            );
        var replaced = await EndReplacedLine(issuers, listings, issuer, input, cancellationToken);
        var existingListingId = listing?.Id ?? Guid.Empty;
        // A withdrawn line claims no symbol, so it never contends with the venue's live lines for one.
        var owners = retired
            ? []
            : await listings
                .GetAll()
                .Where(row =>
                    row.Active
                    && symbolVenues.Contains(row.MarketIdentifierCode)
                    && row.Ticker == input.Ticker
                    && row.Id != existingListingId
                )
                .ToListAsync(cancellationToken);
        // The venue's own directory capture requoted this security's line in another unit: that line ends here and
        // this row is its successor. Any other owner of the symbol, and a unit conflict from any other input, still
        // refuses the write, or two sources disagreeing on a unit would end each other's line every pass.
        var requoted = owners
            .Where(row =>
                !input.ProvisionalIssuer
                && input.DirectorySnapshotId.HasValue
                && row.EquitySecurityId == security.Id
                && EquityDirectoryInstrumentIdentity.QuotedInAnotherUnit(row, input)
            )
            .ToList();
        if (
            registerLed
            && input.TakeSuspendedRegisterTicker
            && owners is [var prior]
            && !prior.IsSecondLine
            && prior.IdentityState != EquityIdentityState.Verified
            && prior.SourceIdentifiers.Any(claim => claim.IsDirectoryListed)
            && prior.SourceIdentifiers.All(claim =>
                !claim.IsDirectoryListed || claim.Source == input.Source
            )
        )
        {
            // Release the venue's unique symbol before writing its new owner, under the same directory lock.
            prior.Active = false;
            prior.IsDirectoryListed = false;
            await issuers.SaveChanges();
            owners.Clear();
        }
        if (owners.Count != requoted.Count)
            throw new InvalidDataException(
                "Directory symbol is already owned by another listing on this venue."
            );
        foreach (var ended in requoted)
        {
            ended.Active = false;
            ended.IsDirectoryListed = false;
        }
        var created = listing == null;
        if (created)
        {
            listing = new EquityListing
            {
                Security = security,
                MarketIdentifierCode = input.MarketIdentifierCode,
                MarketCountryCode = input.MarketCountryCode,
            };
            security.Listings.Add(listing);
        }
        if (
            listing.MarketCountryCode != null
                && listing.MarketCountryCode != input.MarketCountryCode
            || listing.TradingCurrency != null
                && input.TradingCurrency != null
                && listing.TradingCurrency != input.TradingCurrency
            || listing.QuoteUnitMultiplier != null
                && input.QuoteUnitMultiplier != null
                && listing.QuoteUnitMultiplier != input.QuoteUnitMultiplier
        )
            throw new InvalidDataException(
                "Directory quotation units conflict with the existing listing."
            );
        // A register's admission date for a retired line may count from another event than a directory's, so it only fills
        // a gap. A register claim also keeps its first date across a proven share continuation.
        if (
            !retired
            && !registerLed
            && input.ListedOn.HasValue
            && listing.ListedOn.HasValue
            && input.ListedOn != listing.ListedOn
            && !EquityDirectoryAdmissionDate.AcceptsRestatedDate(
                input,
                issuer,
                security,
                listing,
                await issuers
                    .GetSuccessions()
                    .Where(row => row.EquityIssuerId == issuer.Id)
                    .ToListAsync(cancellationToken)
            )
        )
            throw new InvalidDataException(
                "Directory admission date conflicts with the recorded listing."
            );
        listing.ListedOn ??= input.ListedOn;
        listing.MarketCountryCode ??= input.MarketCountryCode;
        listing.TradingCurrency ??= input.TradingCurrency;
        listing.QuoteUnitMultiplier ??= input.QuoteUnitMultiplier;
        if (retired)
            Withdraw(listing, input, created);
        else
        {
            if (registerLed)
            {
                listing.MarketIdentifierCode = input.MarketIdentifierCode;
                listing.DelistedOn = null;
            }
            listing.Ticker = input.Ticker;
            listing.Active = true;
            listing.IsDirectoryListed = true;
            listing.IsSecondLine = input.SecondLine;
            if (input.SecondLine)
                listing.SecondLineIsin = input.Isin;
            listing.IdentitySourceUrl = input.SourceUrl;
            if (
                listing.TradingCurrency != null
                && listing.QuoteUnitMultiplier != null
                && !AwaitsPrices(listing)
            )
                listing.IdentityState = EquityIdentityState.Verified;
        }
        // A retired first line can still present its company. A second line or a preferred share excluded by its
        // market can neither start nor inherit the presentation, even when the exchange proves the succession.
        var canPresent =
            !listing.IsSecondLine
            && !EquityPresentationRule.IsPreferredThatNeverPresents(security, listing);
        if (canPresent && issuer.Presentation == null)
            issuer.Presentation = new EquityIssuerPresentation
            {
                Issuer = issuer,
                Listing = listing,
            };
        if (replaced != null)
        {
            if (listing.IdentityState != EquityIdentityState.Verified)
                throw new InvalidDataException(
                    "The line that replaces a renumbered share's cannot be verified."
                );
            if (canPresent && ReferenceEquals(issuer.Presentation?.Listing, replaced))
                UsEquityDirectory.Present(issuer, listing);
            if (input.ReplacedOn is { } replacedOn)
                await EquityListingSuccessionManager.Store(
                    issuers,
                    replaced,
                    listing,
                    EquityListingSuccessionEvidence.ExchangeNotice,
                    input.SourceUrl,
                    replacedOn,
                    cancellationToken
                );
        }
        if (!retired && !input.SecondLine)
        {
            if (input.HomeListing && !presentable)
                EquityPresentationRule.PresentHomeLine(
                    issuer,
                    listing,
                    input.ExtendedSessionMarketIdentifierCodes,
                    registerLed
                );
            EquityPresentationRule.Apply(
                [issuer],
                input.ExtendedSessionMarketIdentifierCodes,
                input.MarketCurrencies
            );
        }
        var recordId = await evidence.Append(
            input.Source,
            input.SourceUrl,
            input.PayloadJson,
            cancellationToken
        );
        // Neither the provisional decision nor a second line records an issuer identifier for the company.
        if (reassignedSourceIdentifier)
        {
            sourceIdentifier.EquityIssuerId = issuer.Id;
            sourceIdentifier.Issuer = issuer;
            sourceIdentifier.SourceRecordId = recordId;
        }
        else if (sourceIdentifier == null && !input.ProvisionalIssuer && !input.SecondLine)
            issuers.AddSourceIdentifier(
                new EquityIssuerSourceIdentifier
                {
                    Issuer = issuer,
                    Source = input.Source,
                    Identifier = input.SourceIssuerIdentifier,
                    SourceRecordId = recordId,
                }
            );
        if (created && input.ProvisionalIssuer)
            await EquityDirectoryIssuerDisagreement.Record(
                evidence,
                listing,
                input,
                recordId,
                cancellationToken
            );
        if (reconciles)
            await EquityDirectoryIssuerDisagreement.RecordReconciliation(
                evidence,
                input,
                listing,
                recordId,
                cancellationToken
            );
        if (!input.ProvisionalIssuer)
            instruments.Bind(issuers, listing, recordId);
        await issuers.SaveChanges();
        await transaction.CommitAsync(cancellationToken);
        if (reassignedSourceIdentifier)
            scope
                .ServiceProvider.GetService<ILogger<EquityDirectoryIdentityImporter>>()
                ?.LogInformation(
                    "Reassigned directory source issuer identifier {Source}:{Identifier} from former issuer {FormerIssuerId} to successor issuer {SuccessorIssuerId} via proven security {ProvenSecurityId}",
                    input.Source,
                    input.SourceIssuerIdentifier,
                    input.ExpectedFormerIssuerId,
                    issuer.Id,
                    input.ProvenSecurityId
                );
        return listing.Id;
    }

    /// <summary>
    /// Lets an exact home agreement on an ineligible issuer revoke a different provisional claim. The refused row
    /// itself never reaches the listing writer. Recheck the directory snapshot and the claim under the write lock.
    /// </summary>
    public async Task<bool> WithdrawDisprovedProvisionalIssuer(
        EquityDirectoryListingInput input,
        CancellationToken cancellationToken = default
    )
    {
        EquityDirectoryListingInputValidator.Validate(input);
        if (
            !input.HomeListing
            || !input.ConfirmedIssuerByBothSources
            || input.SecondLine
            || !InternationalSecurityIdentifiers.IsValidLei(input.LegalEntityIdentifier)
        )
            return false;
        await using var scope = scopeFactory.CreateAsyncScope();
        var issuers = scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var listings = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var evidence =
            scope.ServiceProvider.GetRequiredService<EquityDirectorySourceRecordRepository>();
        // A refused row without a conflicting claim needs no directory write lock. Reread after taking it.
        if (await ReadOpenContradictedClaim(evidence, input, cancellationToken) == null)
            return false;
        await using var transaction = await issuers.BeginDirectoryIdentityWrite(cancellationToken);
        if (transaction == null)
            throw new InvalidOperationException(
                "Directory imports require an independent relational transaction."
            );
        await RequireCurrentSnapshot(evidence, input, cancellationToken);
        var admission = await ReadOpenContradictedClaim(evidence, input, cancellationToken);
        if (admission == null)
            return false;
        await EquityDirectoryIssuerDisagreement.Withdraw(
            issuers,
            listings,
            evidence,
            input,
            admission,
            cancellationToken
        );
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task<EquityDirectoryIssuerDisagreement.Admission> ReadOpenContradictedClaim(
        EquityDirectorySourceRecordRepository evidence,
        EquityDirectoryListingInput input,
        CancellationToken cancellationToken
    )
    {
        var admission = await EquityDirectoryIssuerDisagreement.Read(
            evidence,
            input.Isin,
            cancellationToken
        );
        return
            admission != null
            && admission.LegalEntityIdentifier != input.LegalEntityIdentifier
            && !await EquityDirectoryIssuerDisagreement.IsWithdrawn(
                evidence,
                input.Isin,
                cancellationToken
            )
            ? admission
            : null;
    }

    private static async Task RequireCurrentSnapshot(
        EquityDirectorySourceRecordRepository evidence,
        EquityDirectoryListingInput input,
        CancellationToken cancellationToken
    )
    {
        if (
            await evidence
                .GetSnapshotStates()
                .AnyAsync(row => row.Source == input.Source, cancellationToken)
            && (
                !input.DirectorySnapshotId.HasValue
                || !await evidence
                    .GetSnapshotStates()
                    .AnyAsync(
                        row =>
                            row.Source == input.Source
                            && row.SourceRecordId == input.DirectorySnapshotId.Value,
                        cancellationToken
                    )
            )
        )
            throw new InvalidDataException(
                "The listing input belongs to a superseded directory snapshot."
            );
    }

    // A second line exists only on a venue code its market lists for them, whoever writes it. The gate read the store before
    // this transaction, so the share must still be held on another market under the locks.
    private static async Task RequireSecondLineAnchor(
        EquityIssuerRepository issuers,
        EquityDirectoryListingInput input,
        CancellationToken cancellationToken
    )
    {
        var market = EquityMarketCatalog.ByMarketIdentifierCode(input.MarketIdentifierCode);
        if (
            market == null
            || !market.SecondLineCodes.Contains(input.MarketIdentifierCode, StringComparer.Ordinal)
        )
            throw new InvalidDataException("This venue admits no second lines.");
        var held = await issuers
            .GetSecondLineAnchors(market.MarketIdentifierCodes)
            .Where(security => security.Isin == input.Isin)
            .Select(security => security.Id)
            .ToListAsync(cancellationToken);
        if (held.Count != 1 || held[0] != input.ProvenSecurityId)
            throw new InvalidDataException(
                "No other market holds the share this second line would join."
            );
    }

    // The line the share had on the venue under its former ISIN, ended without a date, as a directory withdraws one; null
    // where it has none. The ending is saved before the symbol is taken again, because one active line owns it there.
    private static async Task<EquityListing> EndReplacedLine(
        EquityIssuerRepository issuers,
        EquityListingRepository listings,
        EquityIssuer issuer,
        EquityDirectoryListingInput input,
        CancellationToken cancellationToken
    )
    {
        if (input.ReplacesIsin == null)
            return null;
        var replaced = await listings
            .GetAll()
            .Where(row =>
                row.Active
                && row.MarketIdentifierCode == input.MarketIdentifierCode
                && row.Security.Isin == input.ReplacesIsin
            )
            .ToListAsync(cancellationToken);
        if (replaced.Count == 0)
            return null;
        if (replaced.Count > 1 || replaced[0].Security.EquityIssuerId != issuer.Id)
            throw new InvalidDataException(
                "The renumbered share's line is not one line of this issuer on the venue."
            );
        replaced[0].Active = false;
        replaced[0].IsDirectoryListed = false;
        await issuers.SaveChanges();
        return replaced[0];
    }

    // A retired line is stored withdrawn on its last session. A line of the share the directory withdrew keeps its ticker,
    // its source and its identity state and only gains the date; a new line takes the source's short name. Either is
    // verified only with its quotation unit and a confirmed legal identity, the evidence a live line is admitted on.
    private static void Withdraw(
        EquityListing listing,
        EquityDirectoryListingInput input,
        bool created
    )
    {
        if (listing.DelistedOn is { } recorded && recorded != input.DelistedOn)
            throw new InvalidDataException(
                "The register's delisting date conflicts with the recorded one."
            );
        listing.Active = false;
        listing.IsDirectoryListed = false;
        listing.DelistedOn = input.DelistedOn;
        if (!created)
            return;
        listing.Ticker = input.Ticker;
        listing.IdentitySourceUrl = input.SourceUrl;
        if (
            listing.TradingCurrency != null
            && listing.QuoteUnitMultiplier != null
            && input.LegalEntityIdentifier != null
            && !AwaitsPrices(listing)
        )
            listing.IdentityState = EquityIdentityState.Verified;
    }

    // Every venue reader serves verified lines only, so a line left unverified here reaches none of them.
    internal static bool AwaitsPrices(EquityListing listing) =>
        EquityMarketCatalog.CodesAwaitingPrices.Contains(listing.MarketIdentifierCode);

    // Only the source that supplied the current name may replace it, and SEC names always govern.
    internal static string Name(EquityIssuer issuer, EquityDirectoryListingInput input) =>
        string.IsNullOrWhiteSpace(issuer.Name)
        || issuer.Cik == null
            && input.ReplacedIssuerNames.Contains(issuer.Name, StringComparer.OrdinalIgnoreCase)
            ? input.IssuerName
            : issuer.Name;

    internal static List<string> NameAliases(
        EquityIssuer issuer,
        EquityDirectoryListingInput input
    ) =>
        issuer
            .NameAliases.Concat(input.IssuerNameAliases)
            .Append(input.IssuerName)
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // The ISINs whose holders are candidates for the row's issuer, beside the issuers its identifiers name.
    internal static IReadOnlyCollection<string> RelatedIsins(EquityDirectoryListingInput input) =>
        input.LegalEntityIdentifier != null ? input.RelatedIsins
        : input.Isin != null ? [input.Isin]
        : [];

    internal static List<string> EmbeddedCusips(IEnumerable<string> isins) =>
        isins
            .Select(InternationalSecurityIdentifiers.EmbeddedCusip)
            .Where(cusip => cusip != null)
            .Distinct()
            .ToList();

    private sealed record ResolvedIssuer(EquityIssuer Issuer, bool ReassignedSourceIdentifier);

    private static async Task<ResolvedIssuer> ResolveIssuer(
        EquityIssuerRepository repository,
        EquityListingRepository listings,
        EquityDirectorySourceRecordRepository evidence,
        EquityDirectoryListingInput input,
        EquityIssuerSourceIdentifier sourceIdentifier,
        EquityDirectoryInstrumentIdentity instruments,
        CancellationToken cancellationToken
    )
    {
        var candidates = new HashSet<Guid>(instruments.IssuerIds);
        if (sourceIdentifier != null && !input.ExpectedFormerIssuerId.HasValue)
            candidates.Add(sourceIdentifier.EquityIssuerId);
        // A proven issuer is one more candidate, so an identifier that names another issuer still refuses the row.
        if (input.ProvenIssuerId is { } proven)
        {
            if (await repository.Get(proven) == null)
                throw new InvalidDataException(
                    "The issuer the source proved this company to be no longer exists."
                );
            candidates.Add(proven);
        }
        if (input.LegalEntityIdentifier != null)
            candidates.UnionWith(
                await repository
                    .GetByLegalEntityIdentifier(input.LegalEntityIdentifier)
                    .Select(row => row.Id)
                    .ToListAsync(cancellationToken)
            );
        // An exact share must still confront its recorded holder. A provisional share never supplies
        // a sibling issuer, even after its listing was withdrawn and its history remains in the store.
        var related = input.ProvisionalIssuer ? [] : RelatedIsins(input);
        var cusips = EmbeddedCusips(related);
        var admissions = evidence
            .GetAll()
            .Where(record => record.Source == EquityDirectoryIssuerDisagreement.AdmissionSource);
        var reconciled = evidence
            .GetAll()
            .Where(record =>
                record.Source == EquityDirectoryIssuerDisagreement.ReconciliationSource
            );
        var canonical = repository
            .GetSecurities()
            .Where(row =>
                !admissions.Any(record => record.SourceRecordKey == row.Isin)
                || reconciled.Any(record => record.SourceRecordKey == row.Isin)
            );
        candidates.UnionWith(
            await repository
                .GetSecurities()
                .Where(row =>
                    input.Isin != null && row.Isin == input.Isin
                    || input.ReplacesIsin != null && row.Isin == input.ReplacesIsin
                )
                .Select(row => row.EquityIssuerId)
                .Distinct()
                .ToListAsync(cancellationToken)
        );
        if (input.LegalEntityIdentifier != null && related.Count > 0)
            candidates.UnionWith(
                await canonical
                    .Where(row =>
                        row.Isin != null && related.Contains(row.Isin)
                        || row.Cusip != null
                            && cusips.Contains(row.Cusip)
                            && row.Listings.Any(listing =>
                                listing.Active && listing.MarketCountryCode == "US"
                            )
                    )
                    .Select(row => row.EquityIssuerId)
                    .Distinct()
                    .ToListAsync(cancellationToken)
            );
        // A code whose ISIN shares an actively listed security's CUSIP issuer number is another line of that issuer, such
        // as a temporary counter or rights line, never another company; a withdrawn sibling never decides.
        var issuerNumber = InternationalSecurityIdentifiers.CusipIssuerNumber(input.Isin);
        if (issuerNumber != null && !input.ProvisionalIssuer)
            candidates.UnionWith(
                (
                    await canonical
                        .Where(row =>
                            row.Isin.StartsWith(issuerNumber)
                            && row.Listings.Any(listing => listing.Active)
                        )
                        .Select(row => new { row.Isin, row.EquityIssuerId })
                        .ToListAsync(cancellationToken)
                )
                    .Where(row =>
                        InternationalSecurityIdentifiers.CusipIssuerNumber(row.Isin) == issuerNumber
                    )
                    .Select(row => row.EquityIssuerId)
            );
        if (input.ExpectedFormerIssuerId is { } expectedFormerId)
        {
            var provenSecurity = instruments.ProvenSecurity;
            var hasCurrentSnapshot =
                input.DirectorySnapshotId is { } snapshotId
                && await evidence
                    .GetSnapshotStates()
                    .AnyAsync(
                        row => row.Source == input.Source && row.SourceRecordId == snapshotId,
                        cancellationToken
                    );
            if (
                !hasCurrentSnapshot
                || sourceIdentifier == null
                || sourceIdentifier.EquityIssuerId != expectedFormerId
                || provenSecurity == null
                || provenSecurity.EquityIssuerId == expectedFormerId
                || string.IsNullOrWhiteSpace(provenSecurity.Cusip)
                || candidates.Count != 1
                || candidates.Single() != provenSecurity.EquityIssuerId
            )
                throw new InvalidDataException(
                    "Directory identifiers resolve to conflicting issuers; refusing an inferred merge."
                );
            // Lock both issuers in Id order before verifying the former issuer has no live line on any market.
            await repository.LockIssuersForNoKeyUpdate(
                [expectedFormerId, provenSecurity.EquityIssuerId],
                cancellationToken
            );
            if (
                await listings
                    .GetAll()
                    .AnyAsync(
                        row => row.Active && row.Security.EquityIssuerId == expectedFormerId,
                        cancellationToken
                    )
            )
                throw new InvalidDataException(
                    "Directory identifiers resolve to conflicting issuers; refusing an inferred merge."
                );
            return new ResolvedIssuer(
                await repository.Get(provenSecurity.EquityIssuerId),
                ReassignedSourceIdentifier: true
            );
        }
        if (candidates.Count > 1)
            throw new InvalidDataException(
                "Directory identifiers resolve to conflicting issuers; refusing an inferred merge."
            );
        return new ResolvedIssuer(
            candidates.Count == 0 ? null : await repository.Get(candidates.Single()),
            ReassignedSourceIdentifier: false
        );
    }
}
