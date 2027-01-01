using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Exceptions;
using Equibles.Messaging.Contracts.CommonStocks;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.BusinessLogic;

public enum DelistedListingCusipSeedResult
{
    Skipped,
    Seeded,
    Ambiguous,
    ClaimedByAnotherStock,
}

[Service]
public partial class EquityIdentityManager
{
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly IBus _bus;

    public EquityIdentityManager(EquityIssuerRepository commonStockRepository, IBus bus)
    {
        _commonStockRepository = commonStockRepository;
        _bus = bus;
    }

    /// <summary>
    /// Finalizes an authoritative historical CUSIP for one retained listed identity.
    /// The stock row is locked before the listing row so company-sync reactivation and
    /// historical-identity finalization cannot interleave. The listing cutoff and request
    /// checkpoint are revalidated under those locks before any identity is written.
    /// <paramref name="refuse"/> works as in <see cref="RecordListedTickerCusips"/>; a refused pair
    /// is settled as ambiguous, so no later sweep offers it again.
    /// </summary>
    public async Task<DelistedListingCusipSeedResult> SeedDelistedListingCusip(
        Guid listingId,
        string cusip,
        DateOnly settlementDate,
        DateTime sweepStartedAt,
        CancellationToken cancellationToken = default,
        Func<
            IReadOnlyCollection<(string ListedTicker, string Cusip)>,
            Task<IReadOnlySet<string>>
        > refuse = null
    )
    {
        var normalizedCusip = cusip?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(normalizedCusip))
        {
            return DelistedListingCusipSeedResult.Skipped;
        }

        await using var transaction = await _commonStockRepository.BeginCusipIdentityWrite(
            cancellationToken
        );
        var stockId = await _commonStockRepository
            .GetDelistedListings()
            .AsNoTracking()
            .Where(listing => listing.Id == listingId)
            .Select(listing => (Guid?)listing.EquityIssuerId)
            .SingleOrDefaultAsync(cancellationToken);
        if (stockId == null)
        {
            return DelistedListingCusipSeedResult.Skipped;
        }

        EquityIssuer stock = await _commonStockRepository.GetForUpdate(
            stockId.Value,
            cancellationToken
        );
        if (stock == null)
        {
            return DelistedListingCusipSeedResult.Skipped;
        }

        var listing = await _commonStockRepository.GetDelistedListingForUpdate(
            listingId,
            cancellationToken
        );
        if (
            listing == null
            || listing.EquityIssuerId != stock.Id
            || listing.Cusip != null
            || settlementDate > listing.DelistedOn
            || !SamePostgresTimestamp(listing.HistoricalCusipBackfillSweepStartedAt, sweepStartedAt)
            || listing.HistoricalCusipBackfillCandidateOn != settlementDate
            || listing.HistoricalCusipBackfillAmbiguous
            || listing.HistoricalCusipBackfillCandidates.Count != 1
            || !string.Equals(
                listing.HistoricalCusipBackfillCandidates[0],
                normalizedCusip,
                StringComparison.OrdinalIgnoreCase
            )
            || (
                listing.HistoricalCusipBackfillRequestedAt != null
                && listing.HistoricalCusipBackfillRequestedAt > sweepStartedAt
            )
        )
        {
            return DelistedListingCusipSeedResult.Skipped;
        }

        var primaryClaims = await _commonStockRepository
            .GetSecurities()
            .Where(security =>
                security.Cusip != null && security.Cusip.ToUpper() == normalizedCusip
            )
            .Select(security => new { security.Id, security.EquityIssuerId })
            .ToListAsync(cancellationToken);
        var aliasClaims = await _commonStockRepository
            .GetCusipAliases()
            .Where(alias => alias.Cusip.ToUpper() == normalizedCusip)
            .Select(alias => alias.EquityIssuerId)
            .ToListAsync(cancellationToken);
        var listedClaims = await _commonStockRepository
            .GetListedCusips()
            .Where(candidate => candidate.Cusip.ToUpper() == normalizedCusip)
            .Select(candidate => new { candidate.EquityIssuerId, candidate.ListedTicker })
            .ToListAsync(cancellationToken);
        if (
            primaryClaims.Any(claim => claim.EquityIssuerId != stock.Id)
            || aliasClaims.Any(ownerId => ownerId != stock.Id)
            || listedClaims.Any(candidate => candidate.EquityIssuerId != stock.Id)
        )
        {
            return DelistedListingCusipSeedResult.ClaimedByAnotherStock;
        }

        var isPrimary =
            UsEquityDirectory.MainLine(stock) is { MarketCountryCode: "US" }
            && string.Equals(
                listing.ListedTicker,
                UsEquityDirectory.MainLine(stock)?.Ticker,
                StringComparison.OrdinalIgnoreCase
            );
        var exactListedClaim = listedClaims.FirstOrDefault(candidate =>
            candidate.EquityIssuerId == stock.Id
            && string.Equals(
                candidate.ListedTicker,
                listing.ListedTicker,
                StringComparison.OrdinalIgnoreCase
            )
        );
        if (
            (
                isPrimary
                && primaryClaims.Any(claim =>
                    claim.Id != UsEquityDirectory.MainLine(stock).EquitySecurityId
                )
            )
            || aliasClaims.Count > 0
            || (isPrimary && listedClaims.Count > 0)
            || (!isPrimary && primaryClaims.Count > 0)
            || (!isPrimary && listedClaims.Count > 0 && exactListedClaim == null)
            || (
                isPrimary
                && UsEquityDirectory.MainLine(stock).Security.Cusip != null
                && !string.Equals(
                    UsEquityDirectory.MainLine(stock).Security.Cusip,
                    normalizedCusip,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            || (
                refuse != null
                && (await refuse([(listing.ListedTicker, normalizedCusip)])).Contains(
                    normalizedCusip
                )
            )
        )
        {
            listing.HistoricalCusipBackfillAmbiguous = true;
            await _commonStockRepository.SaveChanges();
            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            return DelistedListingCusipSeedResult.Ambiguous;
        }

        var identityAdded = false;
        if (isPrimary && UsEquityDirectory.MainLine(stock).Security.Cusip == null)
        {
            UsEquityDirectory.MainLine(stock).Security.Cusip = normalizedCusip;
            identityAdded = true;
        }
        else if (!isPrimary && exactListedClaim == null)
        {
            _commonStockRepository.AddListedCusip(
                new EquityListingCusipEvidence
                {
                    EquityIssuerId = stock.Id,
                    ListedTicker = listing.ListedTicker,
                    Cusip = normalizedCusip,
                }
            );
            identityAdded = true;
        }

        listing.Cusip = normalizedCusip;
        var resolvedBefore = await ResolveCusips(stock.Id);
        await _commonStockRepository.SaveChanges();
        var changedCusips = await ChangedCusips(stock.Id, resolvedBefore);
        if (transaction != null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        if (identityAdded)
        {
            await _bus.Publish(
                new StockCusipChanged(
                    stock.Id,
                    UsEquityDirectory.MainLine(stock)?.Ticker,
                    null,
                    UsEquityDirectory.MainLine(stock)?.Security?.Cusip,
                    changedCusips
                ),
                cancellationToken
            );
        }

        return DelistedListingCusipSeedResult.Seeded;
    }

    private static bool SamePostgresTimestamp(DateTime? persisted, DateTime expected) =>
        persisted.HasValue && persisted.Value.Ticks / 10 == expected.Ticks / 10;

    /// <summary>
    /// Records CUSIPs a stock USED to trade under, without touching its current one.
    /// <para>
    /// <see cref="SetCusip"/> only ever captures a retirement it witnesses live, so a
    /// CUSIP change that happened before this pipeline first ran leaves no alias — and
    /// every 13F line filed under the retired value stays unmappable forever. AMC's
    /// pre-2023-reverse-split 00165C104 is the shape: `GetTopHolders(AMC, 2022-12-31)`
    /// answered with 4 institutions holding 845 shares, against 274 holding 102M a year
    /// later. The cliff is the CUSIP change, not an ownership event.
    /// </para>
    /// <para>
    /// Callers must have established that the CUSIP belongs to this issuer. Aliases the
    /// table has already claimed are left with their first owner (one CUSIP identifies
    /// one security, ever), so a re-run records nothing and publishes nothing.
    /// </para>
    /// <para>
    /// Recording one publishes <see cref="StockCusipChanged"/> for the same reason
    /// <see cref="SetCusip"/> does: quarterly 13F data sets already marked processed hold
    /// no holdings for lines filed under the newly-mapped CUSIP, and the consumer queues a
    /// rescan of those archives for the CUSIPs the event names.
    /// </para>
    /// </summary>
    public async Task<int> RecordRetiredCusipAliases(
        EquityIssuer commonStock,
        IEnumerable<string> retiredCusips
    )
    {
        ArgumentNullException.ThrowIfNull(commonStock);
        ArgumentNullException.ThrowIfNull(retiredCusips);

        var candidates = retiredCusips
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToUpperInvariant())
            .Where(c =>
                !string.Equals(
                    c,
                    UsEquityDirectory.MainLine(commonStock).Security.Cusip,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0)
        {
            return 0;
        }

        await using var transaction = await _commonStockRepository.BeginCusipIdentityWrite();
        var alreadyRecorded = await _commonStockRepository
            .GetCusipAliases()
            .Where(a => candidates.Contains(a.Cusip.ToUpper()))
            .Select(a => a.Cusip)
            .ToListAsync();
        var taken = new HashSet<string>(alreadyRecorded, StringComparer.OrdinalIgnoreCase);
        taken.UnionWith(
            await _commonStockRepository
                .GetSecurities()
                .Where(security =>
                    security.Cusip != null && candidates.Contains(security.Cusip.ToUpper())
                )
                .Select(security => security.Cusip)
                .ToListAsync()
        );
        // A CUSIP recorded as a sibling LISTING is a different security's current identity —
        // aliasing it would outrank the listing at resolution time and merge the two classes'
        // positions into one row. One CUSIP identifies one security, in both directions.
        taken.UnionWith(
            await _commonStockRepository
                .GetListedCusips()
                .Where(l => candidates.Contains(l.Cusip.ToUpper()))
                .Select(l => l.Cusip)
                .ToListAsync()
        );

        var untaken = candidates.Where(c => !taken.Contains(c)).ToList();
        if (untaken.Count == 0)
        {
            return 0;
        }

        await AddRetiredCusips(commonStock, untaken);
        var recorded = untaken.Count;

        var resolvedBefore = await ResolveCusips(commonStock.Id);
        await _commonStockRepository.SaveChanges();
        var changedCusips = await ChangedCusips(commonStock.Id, resolvedBefore);
        if (transaction != null)
        {
            await transaction.CommitAsync();
        }

        // Root bus, after the write commits — same reasoning as SetCusip: this flow only
        // saves the financial context, so a bus outbox on another context would capture
        // the publish and never deliver it.
        await _bus.Publish(
            new StockCusipChanged(
                commonStock.Id,
                UsEquityDirectory.MainLine(commonStock).Ticker,
                null,
                UsEquityDirectory.MainLine(commonStock).Security.Cusip,
                changedCusips
            )
        );

        return recorded;
    }

    /// <summary>
    /// Records the CUSIPs of a stock's OTHER listed securities — the sibling share
    /// classes, units, and fund series named in <see cref="CommonStock.SecondaryTickers"/> —
    /// as <see cref="EquityListingCusipEvidence"/> rows keyed to the exact listed ticker.
    /// <para>
    /// Distinct from <see cref="RecordRetiredCusipAliases"/> on purpose: an alias is a
    /// retired identity of the PRIMARY security, while these are the current identities
    /// of DIFFERENT securities sharing the filer row. The holdings lane resolves a 13F
    /// line filed under one of these CUSIPs to (stock, listed ticker), so the position
    /// imports as its own class instead of being dropped — or worse, merged into the
    /// primary class's row.
    /// </para>
    /// <para>
    /// Callers must have established the pairing from authoritative symbol+CUSIP data.
    /// A CUSIP already claimed anywhere — as a primary, an alias, or another listing —
    /// keeps its first owner (one CUSIP identifies one security, ever). Candidates whose
    /// ticker is not currently one of the stock's secondary tickers are skipped: the
    /// primary's CUSIP identity lives on the stock row and the alias table alone.
    /// </para>
    /// <para>
    /// Recording anything publishes <see cref="StockCusipChanged"/> for the same reason
    /// the alias recorder does: data sets already marked processed hold no rows for
    /// lines filed under the newly-resolvable CUSIP, and the consumer queues a rescan of
    /// those archives for the CUSIPs the event names.
    /// </para>
    /// <para>
    /// <paramref name="refuse"/> gets the exact pairs about to be stored and returns the CUSIPs not
    /// to store. It runs under the CUSIP identity lock, so what it reads cannot change before the
    /// commit, and never sees a pair this method would reject anyway.
    /// </para>
    /// <para>
    /// <paramref name="heldElsewhere"/> gets the pairs left out because another issuer already holds
    /// the number, with that issuer, so the caller can say what stayed unrecorded.
    /// </para>
    /// </summary>
    public async Task<int> RecordListedTickerCusips(
        EquityIssuer commonStock,
        IReadOnlyCollection<(string ListedTicker, string Cusip)> candidates,
        IReadOnlyCollection<string> authoritativeHistoricalTickers = null,
        Func<
            IReadOnlyCollection<(string ListedTicker, string Cusip)>,
            Task<IReadOnlySet<string>>
        > refuse = null,
        Action<
            IReadOnlyCollection<(string ListedTicker, string Cusip, Guid HeldBy)>
        > heldElsewhere = null
    )
    {
        ArgumentNullException.ThrowIfNull(commonStock);
        ArgumentNullException.ThrowIfNull(candidates);

        var secondaryTickers = new HashSet<string>(
            commonStock
                .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                .Where(nativeListing =>
                    nativeListing.MarketCountryCode == "US"
                    && (
                        nativeListing.IsDirectoryListed
                        && nativeListing.Id != UsEquityDirectory.MainLine(commonStock).Id
                    )
                )
                .Select(nativeListing => nativeListing.Ticker)
                .ToList()
                ?? [],
            StringComparer.OrdinalIgnoreCase
        );
        secondaryTickers.UnionWith(authoritativeHistoricalTickers ?? []);
        var cleaned = candidates
            .Where(c =>
                !string.IsNullOrWhiteSpace(c.ListedTicker) && !string.IsNullOrWhiteSpace(c.Cusip)
            )
            .Select(c => (Ticker: c.ListedTicker.Trim(), Cusip: c.Cusip.Trim().ToUpperInvariant()))
            // Store the SecondaryTickers-side spelling, not the caller's: every consumer joins
            // on this string, and one canonical spelling per listing keeps those joins exact.
            .Select(c =>
                secondaryTickers.TryGetValue(c.Ticker, out var canonical)
                    ? (Ticker: canonical, c.Cusip)
                    : c
            )
            .Where(c =>
                secondaryTickers.Contains(c.Ticker)
                && !string.Equals(
                    c.Cusip,
                    UsEquityDirectory.MainLine(commonStock).Security.Cusip,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            // A CUSIP offered under TWO listed tickers is contradictory feed data; keeping an
            // arbitrary pairing would price the class from the other sibling's series. Drop it —
            // the same refusal the sweep applies to ambiguous symbols.
            .GroupBy(c => c.Cusip, StringComparer.OrdinalIgnoreCase)
            .Where(g =>
                g.Select(c => c.Ticker).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
            )
            .Select(g => g.First())
            .ToList();
        if (cleaned.Count == 0)
        {
            return 0;
        }

        await using var transaction = await _commonStockRepository.BeginCusipIdentityWrite();
        var candidateCusips = cleaned.Select(c => c.Cusip).ToList();
        var taken = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        void Take(IEnumerable<KeyValuePair<string, Guid>> held)
        {
            foreach (var (cusip, holder) in held)
                taken.TryAdd(cusip, holder);
        }
        Take(
            await _commonStockRepository
                .GetListedCusips()
                .Where(l => candidateCusips.Contains(l.Cusip.ToUpper()))
                .Select(l => new KeyValuePair<string, Guid>(l.Cusip, l.EquityIssuerId))
                .ToListAsync()
        );
        Take(
            await _commonStockRepository
                .GetCusipAliases()
                .Where(a => candidateCusips.Contains(a.Cusip.ToUpper()))
                .Select(a => new KeyValuePair<string, Guid>(a.Cusip, a.EquityIssuerId))
                .ToListAsync()
        );
        Take(
            await _commonStockRepository
                .GetSecurities()
                .Where(security =>
                    security.Cusip != null && candidateCusips.Contains(security.Cusip.ToUpper())
                )
                .Select(security => new KeyValuePair<string, Guid>(
                    security.Cusip,
                    security.EquityIssuerId
                ))
                .ToListAsync()
        );

        var storable = cleaned.Where(c => !taken.ContainsKey(c.Cusip)).ToList();
        var elsewhere = cleaned
            .Where(c => taken.TryGetValue(c.Cusip, out var holder) && holder != commonStock.Id)
            .Select(c => (c.Ticker, c.Cusip, taken[c.Cusip]))
            .ToList();
        if (elsewhere.Count > 0)
            heldElsewhere?.Invoke(elsewhere);
        if (refuse != null && storable.Count > 0)
        {
            var refused = await refuse(storable);
            storable.RemoveAll(c => refused.Contains(c.Cusip));
        }

        var recorded = 0;
        foreach (var candidate in storable)
        {
            _commonStockRepository.AddListedCusip(
                new EquityListingCusipEvidence
                {
                    EquityIssuerId = commonStock.Id,
                    ListedTicker = candidate.Ticker,
                    Cusip = candidate.Cusip,
                }
            );
            recorded++;
        }

        if (recorded == 0)
        {
            return 0;
        }

        var resolvedBefore = await ResolveCusips(commonStock.Id);
        await _commonStockRepository.SaveChanges();
        var changedCusips = await ChangedCusips(commonStock.Id, resolvedBefore);
        if (transaction != null)
        {
            await transaction.CommitAsync();
        }

        // Root bus, after the write commits — same reasoning as SetCusip: this flow only
        // saves the financial context, so a bus outbox on another context would capture
        // the publish and never deliver it.
        await _bus.Publish(
            new StockCusipChanged(
                commonStock.Id,
                UsEquityDirectory.MainLine(commonStock).Ticker,
                null,
                UsEquityDirectory.MainLine(commonStock).Security.Cusip,
                changedCusips
            )
        );

        return recorded;
    }

    /// <summary>
    /// Sets a stock's CUSIP. When the value actually changes, publishes
    /// <see cref="StockCusipChanged"/> after SaveChanges so the Holdings module can
    /// backfill quarterly 13F data sets that were processed while this stock
    /// was still unresolvable. A no-op change publishes nothing.
    /// <para>
    /// Replacing a non-null CUSIP (an issuer-level CUSIP change) also records the
    /// retired value as a <see cref="EquityIssuerCusipAlias"/>. Filings keep
    /// referencing the old CUSIP — laggard 13F filers for a quarter or two, and
    /// historical data sets forever — so import-time resolution must keep mapping
    /// it to this stock. Without the alias, the backfill triggered by the change
    /// would silently drop old-CUSIP lines wherever a restatement amendment
    /// deletes and re-inserts a quarter.
    /// </para>
    /// <para>
    /// A same-stock alias may be promoted back to current when a newer authoritative
    /// observation reverses a stale designation. An exact listed-ticker claim may be
    /// promoted only with <paramref name="displacedListedTicker"/>: the authoritative
    /// ticker that now owns the displaced CUSIP. This swaps the two designations instead
    /// of collapsing the sibling security into the primary alias set. The displaced
    /// ticker may be a retired sibling listing; the caller proves it was a distinct class.
    /// </para>
    /// <para>
    /// A sibling security wrongly holding the CUSIP is released only when the caller names
    /// it in <paramref name="releasedSiblingTicker"/> and its own ticker already has a
    /// different listed CUSIP, so the sibling keeps its identity through that claim.
    /// </para>
    /// <para>
    /// A retired security of the same issuer holding the CUSIP is released to a CUSIP-less active
    /// presentation only when the caller names it in <paramref name="renamedPredecessorTicker"/>,
    /// having proven the two tickers never shared a 12(b) cover page, and dated evidence settled on
    /// or after every dated retirement of that security shows the CUSIP trading under the
    /// presentation ticker: the predecessor was this same share before a ticker change.
    /// </para>
    /// <para>
    /// This is a financial-domain event, so it publishes via the root
    /// <see cref="IBus"/> rather than the scoped <c>IPublishEndpoint</c>. A host
    /// that enables a bus outbox on a different context (e.g. the commercial
    /// customer database) would otherwise capture this publish into that context
    /// and never deliver it, since this flow only saves the financial context.
    /// The consumer is idempotent; a publish lost after the save committed is
    /// not retried here (the next resolve sees the stored value and no-ops), and
    /// a later <see cref="StockCusipChanged"/> names only the CUSIPs its own write
    /// changed, so the missed positions wait for the next full 13F re-import.
    /// </para>
    /// </summary>
    public async Task<bool> SetCusip(
        EquityIssuer commonStock,
        string cusip,
        string displacedListedTicker = null,
        string releasedSiblingTicker = null,
        DateOnly? evidenceSettledOn = null,
        string renamedPredecessorTicker = null
    )
    {
        ArgumentNullException.ThrowIfNull(commonStock);

        var observedCusip = UsEquityDirectory.MainLine(commonStock).Security.Cusip;
        var observedTicker = UsEquityDirectory.MainLine(commonStock).Ticker;
        if (string.Equals(observedCusip, cusip, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var normalizedCusip = cusip?.Trim().ToUpperInvariant();
        await using var transaction = await _commonStockRepository.BeginCusipIdentityWrite();
        commonStock =
            await _commonStockRepository.GetForUpdate(commonStock.Id)
            ?? throw new InvalidOperationException(
                $"CommonStock {commonStock.Id} no longer exists."
            );
        if (
            !string.Equals(
                UsEquityDirectory.MainLine(commonStock).Security.Cusip,
                observedCusip,
                StringComparison.OrdinalIgnoreCase
            )
            || !string.Equals(
                UsEquityDirectory.MainLine(commonStock).Ticker,
                observedTicker,
                StringComparison.OrdinalIgnoreCase
            )
        )
            return false;
        // Evidence settled before a successor registrant took the ticker over names the predecessor's
        // share. Read under the lock, so an adoption committed after the caller loaded the issuer still
        // refuses it.
        if (
            evidenceSettledOn is { } settledOn
            && await _commonStockRepository
                .GetSuccessions()
                .AnyAsync(succession =>
                    succession.EquityIssuerId == commonStock.Id && succession.HandoverOn > settledOn
                )
        )
            return false;
        if (
            string.Equals(
                UsEquityDirectory.MainLine(commonStock).Security.Cusip,
                normalizedCusip,
                StringComparison.OrdinalIgnoreCase
            )
        )
            return false;

        var securityId = UsEquityDirectory.MainLine(commonStock).EquitySecurityId;
        var holderIds = await _commonStockRepository
            .GetSecurities()
            .Where(security =>
                security.Id != securityId
                && security.Cusip != null
                && security.Cusip.ToUpper() == normalizedCusip
            )
            .Select(security => security.Id)
            .ToListAsync();
        EquitySecurity releasedHolder = null;
        if (holderIds.Count > 0)
        {
            releasedHolder =
                await FindReleasableSibling(
                    commonStock,
                    holderIds,
                    normalizedCusip,
                    releasedSiblingTicker
                )
                ?? FindRenamedPredecessor(
                    commonStock,
                    holderIds,
                    renamedPredecessorTicker,
                    evidenceSettledOn
                );
            if (releasedHolder == null)
                return false;
        }

        var previousCusip = UsEquityDirectory.MainLine(commonStock).Security.Cusip;
        var claims = await GetCusipClaims(normalizedCusip);
        if (claims.PrimaryOwnerIds.Any(ownerId => ownerId != commonStock.Id))
            return false;

        var promotesOwnAlias =
            claims.Aliases.Count > 0
            && claims.Aliases.All(alias => alias.EquityIssuerId == commonStock.Id);
        var promotesExactListing =
            claims.Listings.Count > 0
            && claims.Listings.All(listing =>
                listing.EquityIssuerId == commonStock.Id
                && string.Equals(
                    listing.ListedTicker,
                    UsEquityDirectory.MainLine(commonStock).Ticker,
                    StringComparison.OrdinalIgnoreCase
                )
            );
        if (
            (claims.Aliases.Count > 0 && !promotesOwnAlias)
            || (claims.Listings.Count > 0 && !promotesExactListing)
        )
            return false;

        if (promotesExactListing)
        {
            if (
                !await TryStageExactListingPromotion(
                    commonStock,
                    previousCusip,
                    displacedListedTicker,
                    claims.Aliases,
                    claims.Listings
                )
            )
                return false;
        }
        else
        {
            if (promotesOwnAlias)
            {
                foreach (var alias in claims.Aliases)
                    await RemoveCusipAlias(alias);
            }
            await StageRetiredCusip(commonStock, previousCusip);
        }

        // Released only after every refusal, so a refused call leaves no pending change behind.
        if (releasedHolder != null)
            releasedHolder.Cusip = null;
        UsEquityDirectory.MainLine(commonStock).Security.Cusip = normalizedCusip;
        if (normalizedCusip != null)
            await EndLateSeries(commonStock.Id, normalizedCusip);
        await AdvanceOwnLateSeries(commonStock.Id);

        var resolvedBefore = await ResolveCusips(commonStock.Id);
        await _commonStockRepository.SaveChanges();
        var changedCusips = await ChangedCusips(commonStock.Id, resolvedBefore);
        if (transaction != null)
        {
            await transaction.CommitAsync();
        }

        // Publish via the root bus (bypasses any bus outbox) after the write commits.
        await _bus.Publish(
            new StockCusipChanged(
                commonStock.Id,
                UsEquityDirectory.MainLine(commonStock).Ticker,
                previousCusip,
                normalizedCusip,
                changedCusips
            )
        );
        return true;
    }

    // The CUSIPs the issuer claims, each resolved as the importer resolves it, against every
    // issuer's claims: read before a write is saved and again after it, the difference is what a
    // published change names. Both reads run before the commit, under the identity lock, so a
    // failed read rolls the write back with its event.
    private async Task<CusipSnapshot> ResolveCusips(Guid issuerId, CusipSnapshot earlier = null)
    {
        var own = await CusipResolution.Load(
            _commonStockRepository,
            _commonStockRepository.GetAll().Where(issuer => issuer.Id == issuerId),
            cusips: null,
            CancellationToken.None
        );
        var cusips = own
            .Securities.Select(claim => claim.Cusip)
            .Concat(own.Aliases.Select(claim => claim.Cusip))
            .Concat(own.Listed.Select(claim => claim.Cusip))
            .Concat(earlier?.Cusips ?? [])
            .Where(cusip => !string.IsNullOrWhiteSpace(cusip))
            .Select(cusip => cusip.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);
        var resolved =
            cusips.Count == 0
                ? []
                : CusipResolution.Resolve(
                    await CusipResolution.Load(
                        _commonStockRepository,
                        _commonStockRepository.GetAll(),
                        cusips.ToList(),
                        CancellationToken.None
                    ),
                    contested: []
                );
        return new CusipSnapshot(cusips, resolved);
    }

    private sealed record CusipSnapshot(
        HashSet<string> Cusips,
        Dictionary<string, CusipTarget> Resolved
    )
    {
        public CusipTarget? Target(string cusip) =>
            Resolved.TryGetValue(cusip, out var target) ? target : null;
    }

    // Every CUSIP that resolves to another security, or newly to one or to none, since the earlier
    // snapshot, with every other CUSIP of the listings those left or joined: the importer stores a
    // listing's CUSIPs as one row, so a change to one changes what its row should hold. A CUSIP
    // the issuer did not claim before counts as changed, whatever it resolved to.
    private async Task<List<string>> ChangedCusips(Guid issuerId, CusipSnapshot earlier)
    {
        var now = await ResolveCusips(issuerId, earlier);
        var changed = now
            .Cusips.Where(cusip =>
                !earlier.Cusips.Contains(cusip) || earlier.Target(cusip) != now.Target(cusip)
            )
            .ToHashSet(StringComparer.Ordinal);
        var listings = changed
            .SelectMany(cusip => new[] { earlier.Target(cusip), now.Target(cusip) })
            .Where(target => target != null)
            .ToHashSet();
        return now
            .Cusips.Where(cusip =>
                changed.Contains(cusip)
                || listings.Contains(earlier.Target(cusip))
                || listings.Contains(now.Target(cusip))
            )
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private async Task<(
        List<Guid> PrimaryOwnerIds,
        List<EquityIssuerCusipAlias> Aliases,
        List<EquityListingCusipEvidence> Listings
    )> GetCusipClaims(string normalizedCusip)
    {
        var primaryOwnerIds = await _commonStockRepository
            .GetSecurities()
            .Where(security =>
                security.Cusip != null && security.Cusip.ToUpper() == normalizedCusip
            )
            .Select(security => security.EquityIssuerId)
            .ToListAsync();
        var aliases = await _commonStockRepository
            .GetCusipAliases()
            .Where(candidate => candidate.Cusip.ToUpper() == normalizedCusip)
            .ToListAsync();
        var listings = await _commonStockRepository
            .GetListedCusips()
            .Where(candidate => candidate.Cusip.ToUpper() == normalizedCusip)
            .ToListAsync();
        return (primaryOwnerIds, aliases, listings);
    }

    /// <summary>
    /// Moves a CUSIP from the security trading as <paramref name="holderTicker"/> to the sibling
    /// class trading as <paramref name="siblingTicker"/>, which the caller proved is distinct.
    /// </summary>
    /// <remarks>
    /// The holder keeps only its own listed claim, promoted when it is the presentation and the
    /// claim is uncontested. The sibling receives the CUSIP as its security's when it is the
    /// presentation, as a listed claim otherwise.
    /// </remarks>
    public async Task<bool> ReassignSiblingCusip(
        Guid issuerId,
        string cusip,
        string holderTicker,
        string siblingTicker,
        CancellationToken cancellationToken = default
    )
    {
        var normalizedCusip = cusip?.Trim().ToUpperInvariant();
        var holderSymbol = holderTicker?.Trim().ToUpperInvariant();
        var siblingSymbol = siblingTicker?.Trim().ToUpperInvariant();
        if (
            string.IsNullOrEmpty(normalizedCusip)
            || string.IsNullOrEmpty(holderSymbol)
            || string.IsNullOrEmpty(siblingSymbol)
            || holderSymbol == siblingSymbol
        )
            return false;

        await using var transaction = await _commonStockRepository.BeginCusipIdentityWrite(
            cancellationToken
        );
        var stock = await _commonStockRepository.GetForUpdate(issuerId, cancellationToken);
        if (stock?.Presentation == null)
            return false;
        var holder = SoleSecurityTrading(stock, holderSymbol);
        var sibling = SoleSecurityTrading(stock, siblingSymbol);
        if (
            holder == null
            || sibling == null
            || holder.Id == sibling.Id
            || !string.Equals(holder.Cusip, normalizedCusip, StringComparison.OrdinalIgnoreCase)
            || sibling.Cusip != null
        )
            return false;

        // One owner per CUSIP: nothing else may hold it, and a sibling with a listed CUSIP of its
        // own contradicts the observation.
        var heldElsewhere = await _commonStockRepository
            .GetSecurities()
            .AnyAsync(
                security =>
                    security.Id != holder.Id
                    && security.Cusip != null
                    && security.Cusip.ToUpper() == normalizedCusip,
                cancellationToken
            );
        var aliased = await _commonStockRepository
            .GetCusipAliases()
            .AnyAsync(alias => alias.Cusip.ToUpper() == normalizedCusip, cancellationToken);
        var listedClaims = await _commonStockRepository
            .GetListedCusips()
            .Where(listing =>
                listing.EquityIssuerId == stock.Id || listing.Cusip.ToUpper() == normalizedCusip
            )
            .ToListAsync(cancellationToken);
        if (
            heldElsewhere
            || aliased
            || listedClaims.Any(listing =>
                string.Equals(listing.Cusip, normalizedCusip, StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    listing.ListedTicker,
                    siblingSymbol,
                    StringComparison.OrdinalIgnoreCase
                )
            )
        )
            return false;

        var presentationSecurityId = UsEquityDirectory.MainLine(stock).EquitySecurityId;
        var previousPresentationCusip = UsEquityDirectory.MainLine(stock).Security.Cusip;
        var holderClaims = listedClaims
            .Where(listing =>
                string.Equals(
                    listing.ListedTicker,
                    holderSymbol,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .ToList();
        holder.Cusip = null;
        if (
            holder.Id == presentationSecurityId
            && holderClaims.Count == 1
            && await IsSoleClaim(holderClaims[0], cancellationToken)
        )
        {
            holder.Cusip = holderClaims[0].Cusip.ToUpperInvariant();
            _commonStockRepository.DeleteListedCusip(holderClaims[0]);
        }
        if (sibling.Id == presentationSecurityId)
            sibling.Cusip = normalizedCusip;
        else
            _commonStockRepository.AddListedCusip(
                new EquityListingCusipEvidence
                {
                    EquityIssuerId = stock.Id,
                    ListedTicker = sibling
                        .Listings.First(listing =>
                            listing.MarketCountryCode == "US"
                            && listing.Ticker.ToUpperInvariant() == siblingSymbol
                        )
                        .Ticker,
                    Cusip = normalizedCusip,
                }
            );

        var resolvedBefore = await ResolveCusips(stock.Id);
        await _commonStockRepository.SaveChanges();
        var changedCusips = await ChangedCusips(stock.Id, resolvedBefore);
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);

        await _bus.Publish(
            new StockCusipChanged(
                stock.Id,
                UsEquityDirectory.MainLine(stock).Ticker,
                previousPresentationCusip,
                UsEquityDirectory.MainLine(stock).Security.Cusip,
                changedCusips
            ),
            cancellationToken
        );
        return true;
    }

    // A listed CUSIP also held by a security, an alias or another listing is contested, and
    // promoting it would let one claim win where the resolver drops all of them.
    private async Task<bool> IsSoleClaim(
        EquityListingCusipEvidence claim,
        CancellationToken cancellationToken
    )
    {
        var cusip = claim.Cusip.ToUpperInvariant();
        return !await _commonStockRepository
                .GetSecurities()
                .AnyAsync(
                    security => security.Cusip != null && security.Cusip.ToUpper() == cusip,
                    cancellationToken
                )
            && !await _commonStockRepository
                .GetCusipAliases()
                .AnyAsync(alias => alias.Cusip.ToUpper() == cusip, cancellationToken)
            && !await _commonStockRepository
                .GetListedCusips()
                .AnyAsync(
                    listing => listing.Id != claim.Id && listing.Cusip.ToUpper() == cusip,
                    cancellationToken
                );
    }

    // The one security whose only US ticker is this symbol; anything else is ambiguous.
    private static EquitySecurity SoleSecurityTrading(EquityIssuer stock, string symbol)
    {
        var matches = stock
            .Securities.Where(security =>
                security.Listings.Any(listing =>
                    listing.MarketCountryCode == "US" && listing.Ticker.ToUpperInvariant() == symbol
                )
            )
            .Take(2)
            .ToList();
        if (matches.Count != 1)
            return null;
        var tickers = matches[0]
            .Listings.Where(listing => listing.MarketCountryCode == "US")
            .Select(listing => listing.Ticker.ToUpperInvariant())
            .Distinct()
            .Count();
        return tickers == 1 ? matches[0] : null;
    }

    // The sibling keeps its identity through its own listed-CUSIP claim, so releasing the wrongly
    // held CUSIP never leaves that class unresolvable.
    private async Task<EquitySecurity> FindReleasableSibling(
        EquityIssuer commonStock,
        IReadOnlyCollection<Guid> holderIds,
        string normalizedCusip,
        string releasedSiblingTicker
    )
    {
        var siblingTicker = releasedSiblingTicker?.Trim().ToUpperInvariant();
        if (siblingTicker == null || holderIds.Count != 1)
            return null;
        var holder = commonStock.Securities.SingleOrDefault(security =>
            security.Id == holderIds.Single()
        );
        var holderTickers = holder
            ?.Listings.Where(listing => listing.MarketCountryCode == "US")
            .Select(listing => listing.Ticker.ToUpperInvariant())
            .Distinct()
            .ToList();
        if (
            holder == null
            || holderTickers.Count != 1
            || holderTickers[0] != siblingTicker
            || string.Equals(
                siblingTicker,
                UsEquityDirectory.MainLine(commonStock).Ticker,
                StringComparison.OrdinalIgnoreCase
            )
        )
            return null;

        var siblingClaims = await _commonStockRepository
            .GetListedCusips()
            .Where(listing =>
                listing.EquityIssuerId == commonStock.Id
                && listing.ListedTicker.ToUpper() == siblingTicker
            )
            .Select(listing => listing.Cusip.ToUpper())
            .ToListAsync();
        if (siblingClaims.Count != 1 || siblingClaims[0] == normalizedCusip)
            return null;

        return holder;
    }

    // The presentation's own share under its former ticker: retired by dated evidence that
    // already settled under the new ticker, and the same kind of security. A product the reference
    // directory ever listed is a fund series of its own, never a renamed predecessor.
    private static EquitySecurity FindRenamedPredecessor(
        EquityIssuer commonStock,
        IReadOnlyCollection<Guid> holderIds,
        string renamedPredecessorTicker,
        DateOnly? evidenceSettledOn
    )
    {
        var predecessorTicker = renamedPredecessorTicker?.Trim().ToUpperInvariant();
        var presentation = UsEquityDirectory.MainLine(commonStock);
        if (
            predecessorTicker == null
            || evidenceSettledOn is not { } settledOn
            || holderIds.Count != 1
            || presentation.Security.Cusip != null
            || !presentation.Active
            || presentation.DelistedOn != null
            || presentation.WasReferenceListed
            || string.Equals(
                predecessorTicker,
                presentation.Ticker,
                StringComparison.OrdinalIgnoreCase
            )
        )
            return null;

        var holder = commonStock.Securities.SingleOrDefault(security =>
            security.Id == holderIds.Single() && security.Id != presentation.EquitySecurityId
        );
        // A quotation the company never requested abroad says nothing about where the security trades.
        var holderLines = holder?.Listings.Where(listing => !listing.IsSecondLine).ToList();
        if (
            holder == null
            || holderLines.Count == 0
            || holderLines.Any(listing =>
                (listing.Active && listing.DelistedOn == null)
                || listing.DelistedOn > settledOn
                || listing.WasReferenceListed
            )
            || !SameKind(holder.SecurityType, presentation.Security.SecurityType)
            || !SameKind(holder.RegistrationType, presentation.Security.RegistrationType)
            || holder.SecurityType
                is EquitySecurityKind.ExchangeTradedFund
                    or EquitySecurityKind.ExchangeTradedNote
        )
            return null;

        var holderTickers = holder
            .Listings.Where(listing => listing.MarketCountryCode == "US")
            .Select(listing => listing.Ticker.ToUpperInvariant())
            .Distinct()
            .ToList();
        return holderTickers.Count == 1 && holderTickers[0] == predecessorTicker ? holder : null;
    }

    // An unclassified side states nothing, so only two known, different kinds disagree.
    private static bool SameKind<TKind>(TKind first, TKind second)
        where TKind : struct, Enum =>
        EqualityComparer<TKind>.Default.Equals(first, default)
        || EqualityComparer<TKind>.Default.Equals(second, default)
        || EqualityComparer<TKind>.Default.Equals(first, second);

    private async Task<bool> TryStageExactListingPromotion(
        EquityIssuer commonStock,
        string previousCusip,
        string displacedListedTicker,
        IReadOnlyCollection<EquityIssuerCusipAlias> promotedAliases,
        IReadOnlyCollection<EquityListingCusipEvidence> promotedListings
    )
    {
        // A security holding no CUSIP (a successor adoption released it) displaces nothing: its
        // presentation ticker's own listed claim simply becomes its CUSIP.
        if (previousCusip == null)
        {
            foreach (var alias in promotedAliases)
                await RemoveCusipAlias(alias);
            foreach (var listing in promotedListings)
                _commonStockRepository.DeleteListedCusip(listing);
            return true;
        }
        var displacedTicker = displacedListedTicker?.Trim().ToUpperInvariant();
        if (displacedTicker == null)
            return false;
        var retiredTickers = await _commonStockRepository
            .GetDelistedListings()
            .Where(listing => listing.EquityIssuerId == commonStock.Id)
            .Select(listing => listing.ListedTicker.ToUpper())
            .ToListAsync();
        if (
            !commonStock
                .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                .Where(nativeListing =>
                    nativeListing.MarketCountryCode == "US"
                    && nativeListing.Id != UsEquityDirectory.MainLine(commonStock).Id
                    && (
                        nativeListing.IsDirectoryListed
                        || (
                            retiredTickers.Contains(nativeListing.Ticker.ToUpperInvariant())
                            && nativeListing.EquitySecurityId
                                != UsEquityDirectory.MainLine(commonStock).EquitySecurityId
                        )
                    )
                )
                .Select(nativeListing => nativeListing.Ticker)
                .ToList()
                .Contains(displacedTicker, StringComparer.OrdinalIgnoreCase)
        )
            return false;

        var claims = await GetDisplacedCusipClaims(commonStock, previousCusip);
        if (!CanAssignDisplacedListing(commonStock, displacedTicker, claims))
            return false;

        foreach (var alias in promotedAliases)
            await RemoveCusipAlias(alias);
        foreach (var listing in promotedListings)
            _commonStockRepository.DeleteListedCusip(listing);
        foreach (var alias in claims.Aliases)
            await RemoveCusipAlias(alias);
        if (claims.Listings.Count == 0)
        {
            _commonStockRepository.AddListedCusip(
                new EquityListingCusipEvidence
                {
                    EquityIssuerId = commonStock.Id,
                    ListedTicker = displacedTicker,
                    Cusip = previousCusip.ToUpperInvariant(),
                }
            );
        }
        return true;
    }

    private async Task<(
        bool PrimaryClaimedElsewhere,
        List<EquityIssuerCusipAlias> Aliases,
        List<EquityListingCusipEvidence> Listings
    )> GetDisplacedCusipClaims(EquityIssuer commonStock, string previousCusip)
    {
        var normalized = previousCusip.ToUpperInvariant();
        var primaryClaimedElsewhere = await _commonStockRepository
            .GetAll()
            .AnyAsync(stock =>
                stock.Id != commonStock.Id
                && stock.Securities.Any(security =>
                    security.Cusip != null && security.Cusip.ToUpper() == normalized
                )
            );
        var aliases = await _commonStockRepository
            .GetCusipAliases()
            .Where(alias => alias.Cusip.ToUpper() == normalized)
            .ToListAsync();
        var listings = await _commonStockRepository
            .GetListedCusips()
            .Where(listing => listing.Cusip.ToUpper() == normalized)
            .ToListAsync();
        return (primaryClaimedElsewhere, aliases, listings);
    }

    private static bool CanAssignDisplacedListing(
        EquityIssuer commonStock,
        string displacedTicker,
        (
            bool PrimaryClaimedElsewhere,
            List<EquityIssuerCusipAlias> Aliases,
            List<EquityListingCusipEvidence> Listings
        ) claims
    ) =>
        !claims.PrimaryClaimedElsewhere
        && claims.Aliases.All(alias => alias.EquityIssuerId == commonStock.Id)
        && claims.Listings.All(listing =>
            listing.EquityIssuerId == commonStock.Id
            && string.Equals(
                listing.ListedTicker,
                displacedTicker,
                StringComparison.OrdinalIgnoreCase
            )
        );

    /// <summary>
    /// Stages, without saving, the release of the identity the presentation security carried across
    /// a successor registrant's handover, and returns the CUSIP and ISIN it released. A new registrant's
    /// shares usually carry a new CUSIP, so the predecessor's becomes an alias (its filings keep
    /// resolving here), the ISIN numbered after a retired CUSIP clears, and so does the venue-stated
    /// kind, which would otherwise refuse the successor's share as a type conflict once re-proven.
    /// The caller holds the directory identity lock, the CUSIP identity lock and the issuer row, in
    /// that order, and saves.
    /// </summary>
    public async Task<(string Cusip, string Isin)> StagePredecessorIdentityRelease(
        EquityIssuer issuer,
        DateOnly handoverOn
    )
    {
        ArgumentNullException.ThrowIfNull(issuer);
        var security = UsEquityDirectory.MainLine(issuer)?.Security;
        if (security == null)
            return (null, null);
        var held = security.Cusip?.Trim().ToUpperInvariant();
        var since = handoverOn.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var aliases = await _commonStockRepository
            .GetCusipAliases()
            .Where(alias => alias.EquityIssuerId == issuer.Id)
            .Select(alias => new { alias.Cusip, alias.CreationTime })
            .ToListAsync();
        // A CUSIP retired on or after the handover was replaced by one the lanes proved from the
        // successor's own evidence, so the held CUSIP stays. The historical fails sweep also adds
        // aliases, but only ones sharing the held CUSIP's issuer number, so those prove no replacement.
        var replacedSince =
            held != null
            && aliases.Any(alias =>
                alias.CreationTime >= since && !CusipIdentity.SameIssuer(alias.Cusip, held)
            );
        if (held != null && !replacedSince && !await IsReleasable(security, held))
            return (null, null);
        var releasedCusip = held != null && !replacedSince ? held : null;
        var kept = releasedCusip == null ? held : null;

        // ISO 6166 numbers the ISIN of a North American or CINS-numbered share after its CUSIP: one
        // embedding a CUSIP this issuer retired is the predecessor's; one embedding another number was
        // proven by its own lane and is left to it.
        var retired = aliases
            .Select(alias => alias.Cusip.ToUpperInvariant())
            .Append(releasedCusip)
            .Where(cusip => cusip != null && cusip != kept)
            .ToHashSet(StringComparer.Ordinal);
        var releasedIsin =
            security.Isin is { Length: 12 } isin
            && retired.Contains(isin.Substring(2, 9).ToUpperInvariant())
                ? security.Isin
                : null;
        if (releasedCusip == null && releasedIsin == null)
            return (null, null);

        await StageRetiredCusip(issuer, releasedCusip);
        if (releasedCusip != null)
            security.Cusip = null;
        if (releasedIsin != null)
            security.Isin = null;
        security.SecurityType = EquitySecurityKind.Unknown;
        return (releasedCusip, releasedIsin);
    }

    // Resolution drops a CUSIP two securities claim, and lets a listing or another issuer's alias win
    // once the security lets go of it; releasing a contested CUSIP would hand its holdings to that claim.
    private async Task<bool> IsReleasable(EquitySecurity security, string cusip) =>
        !await _commonStockRepository
            .GetSecurities()
            .AnyAsync(other =>
                other.Id != security.Id && other.Cusip != null && other.Cusip.ToUpper() == cusip
            )
        && !await _commonStockRepository
            .GetListedCusips()
            .AnyAsync(listing => listing.Cusip.ToUpper() == cusip)
        && !await _commonStockRepository
            .GetCusipAliases()
            .AnyAsync(alias =>
                alias.EquityIssuerId != security.EquityIssuerId && alias.Cusip.ToUpper() == cusip
            );

    private async Task StageRetiredCusip(EquityIssuer commonStock, string previousCusip)
    {
        if (previousCusip == null)
            return;

        var normalized = previousCusip.ToUpperInvariant();
        var alreadyClaimed =
            await _commonStockRepository
                .GetCusipAliases()
                .AnyAsync(alias => alias.Cusip.ToUpper() == normalized)
            || await _commonStockRepository
                .GetListedCusips()
                .AnyAsync(listing => listing.Cusip.ToUpper() == normalized);
        if (!alreadyClaimed)
        {
            await AddRetiredCusips(commonStock, [normalized]);
        }
    }

    // Records which security carried each number and when the fails archive saw it trade. The proof
    // stays empty: this caller has not judged the number with the handover rule.
    private async Task AddRetiredCusips(
        EquityIssuer commonStock,
        IReadOnlyCollection<string> cusips
    )
    {
        var settled = await _commonStockRepository.GetCusipSettlementDates(cusips);
        foreach (var cusip in cusips)
        {
            var dates = settled.GetValueOrDefault(cusip);
            _commonStockRepository.AddCusipAlias(
                new EquityIssuerCusipAlias
                {
                    EquityIssuerId = commonStock.Id,
                    Cusip = cusip,
                    EquitySecurityId = UsEquityDirectory.MainLine(commonStock).Security.Id,
                    FirstSettledOn = dates?.FirstSettledOn,
                    LastSettledOn = dates?.LastSettledOn,
                }
            );
        }
    }

    /// <summary>
    /// Attaches an additional CIK to a stock — a predecessor registrant after a holdco
    /// reorganisation (Exxon's 2026 reorg moved XOM to a new CIK and left the entire
    /// filing and fact history on the old one, GH-7041) or a co-registrant subsidiary.
    /// Operator-driven: no SEC feed states successorship in structured form, so the
    /// association is a human decision; everything downstream is automatic — filing
    /// discovery and the document scraper enumerate every attached CIK each sweep, and
    /// the published <see cref="StockSecondaryCikAttached"/> resets the financial-facts
    /// checkpoint so the predecessor's full XBRL history imports on the next cycle.
    /// Returns null on success, otherwise a reason the attachment was refused.
    /// </summary>
    public async Task<string> AttachSecondaryCik(EquityIssuer commonStock, string cik)
    {
        ArgumentNullException.ThrowIfNull(commonStock);

        var normalized = NormalizeCik(cik);
        if (normalized == null)
        {
            return $"'{cik}' is not a valid CIK — expected up to ten digits.";
        }
        if (normalized == NormalizeCik(commonStock.Cik))
        {
            return $"CIK {normalized} is already this stock's primary CIK.";
        }
        if (commonStock.SecondaryCiks.Contains(normalized))
        {
            return $"CIK {normalized} is already attached to this stock.";
        }

        // One CIK belongs to one stock, ever — attaching a CIK another row owns
        // (as primary or secondary) would merge two companies' filings.
        var owner = await _commonStockRepository
            .GetAll()
            .Where(cs => cs.Cik == normalized || cs.SecondaryCiks.Contains(normalized))
            .Select(cs => new
            {
                DisplayName = cs.Presentation == null
                    ? cs.Name ?? cs.Cik
                    : cs.Presentation.Listing.Ticker,
            })
            .FirstOrDefaultAsync();
        if (owner != null)
        {
            return $"CIK {normalized} already belongs to {owner.DisplayName}.";
        }

        commonStock.SecondaryCiks = [.. commonStock.SecondaryCiks, normalized];
        await _commonStockRepository.SaveChanges();

        // Publish via the root bus (bypasses any bus outbox) after the write commits.
        await _bus.Publish(
            new StockSecondaryCikAttached(
                commonStock.Id,
                UsEquityDirectory.MainLine(commonStock)?.Ticker,
                normalized
            )
        );
        return null;
    }

    /// <summary>
    /// Removes a previously attached secondary CIK. Already-imported documents and
    /// facts stay (they were the operator's deliberate backfill); the scrapers simply
    /// stop sweeping the detached CIK. Returns null on success, otherwise a reason.
    /// </summary>
    public async Task<string> DetachSecondaryCik(EquityIssuer commonStock, string cik)
    {
        ArgumentNullException.ThrowIfNull(commonStock);

        // Normalize BOTH sides: AttachSecondaryCik always stores normalized values,
        // but the company sync's subsidiary attach writes SEC's value verbatim — a
        // zero-padded stored CIK must still be removable.
        var normalized = NormalizeCik(cik);
        if (
            normalized == null
            || !commonStock.SecondaryCiks.Any(c => NormalizeCik(c) == normalized)
        )
        {
            return $"CIK {cik} is not attached to this stock.";
        }

        commonStock.SecondaryCiks = commonStock
            .SecondaryCiks.Where(c => NormalizeCik(c) != normalized)
            .ToList();
        await _commonStockRepository.SaveChanges();
        return null;
    }

    // CIKs are stored with leading zeros trimmed (matching SEC filer CIKs elsewhere in
    // the model); a CIK is one to ten digits.
    internal static string NormalizeCik(string cik)
    {
        var trimmed = cik?.Trim().TrimStart('0');
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 10 || !trimmed.All(char.IsAsciiDigit))
        {
            return null;
        }
        return trimmed;
    }

    /// <summary>
    /// Stages a <see cref="EquityIssuerTickerAlias"/> for a primary ticker the stock is
    /// abandoning, so URLs published under the old symbol can 301 to the current one.
    /// Stages only — no SaveChanges: the caller is the SEC sync mid-rename, and the alias
    /// must commit (or roll back) atomically with the rename itself.
    /// <para>
    /// Semantics differ from the CUSIP alias on purpose. A CUSIP identifies one security
    /// forever, so the first owner keeps a retired CUSIP; tickers are recycled across
    /// unrelated issuers, so redirects are last-writer-wins:
    /// an alias equal to any LIVE primary or secondary ticker is never recorded (the live
    /// symbol would shadow it anyway — recording it would only seed a stale row for the
    /// day the live holder renames); and recording a symbol another stock retired earlier
    /// deletes that stale alias first — the most recent holder owns the redirect.
    /// </para>
    /// Returns the staged entity, or null when nothing was staged, so the caller can
    /// detach it if the surrounding update is rolled back.
    /// </summary>
    public async Task<EquityIssuerTickerAlias> RecordTickerAlias(
        EquityIssuer commonStock,
        string retiredTicker
    )
    {
        ArgumentNullException.ThrowIfNull(commonStock);

        if (
            string.IsNullOrWhiteSpace(retiredTicker)
            || string.Equals(
                retiredTicker.Trim(),
                UsEquityDirectory.MainLine(commonStock)?.Ticker,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            return null;
        }

        var normalized = retiredTicker.Trim().ToUpperInvariant();

        // A retained live listing is not a retired URL, regardless of the presentation choice.
        if (
            commonStock.Securities.Any(security =>
                security.Listings.Any(listing =>
                    listing.MarketCountryCode == "US"
                    && listing.Active
                    && (listing.IsDirectoryListed || listing.IsReferenceListed)
                    && string.Equals(listing.Ticker, normalized, StringComparison.OrdinalIgnoreCase)
                )
            )
        )
            return null;

        // Never shadow a live symbol: if any OTHER stock currently lists it (primary or
        // secondary), the live resolution wins on every lookup and the alias would only
        // linger as a wrong redirect after that holder eventually renames. The caller is the
        // sync MID-RENAME — this stock's own row still holds the retired symbol in the
        // database (the new ticker is staged in memory, unflushed, and EF never flushes
        // before a query) — so the check must exclude the stock itself or it matches its own
        // stale row and no alias is ever recorded on the one path that matters.
        var liveHolder = await _commonStockRepository
            .GetAll()
            .AnyAsync(issuer =>
                issuer.Id != commonStock.Id
                && issuer.Securities.Any(security =>
                    security.Listings.Any(listing =>
                        listing.MarketCountryCode == "US"
                        && listing.Active
                        && (listing.IsDirectoryListed || listing.IsReferenceListed)
                        && listing.Ticker == normalized
                    )
                )
            );
        if (liveHolder)
        {
            return null;
        }

        // Re-adoption cleanup — the deletion half of last-writer-wins the redirect design
        // depends on: the symbol this stock is renaming TO may sit in the alias map from an
        // earlier retirement (its own A→B→A round trip, or another issuer's). Once it is live
        // again the alias is at best shadowed and at worst a wrong redirect, so it goes.
        var adopted = UsEquityDirectory.MainLine(commonStock)?.Ticker?.ToUpperInvariant();
        if (adopted != null)
        {
            var staleAdopted = await _commonStockRepository
                .GetTickerAliases()
                .FirstOrDefaultAsync(a => a.Ticker == adopted);
            if (staleAdopted != null)
            {
                _commonStockRepository.DeleteTickerAlias(staleAdopted);
            }
        }

        // Last-writer-wins: a symbol another stock retired earlier now belongs to this
        // stock's history — delete the stale alias so the unique index accepts the new
        // row (also covers this stock re-retiring a symbol it held twice).
        var existing = await _commonStockRepository
            .GetTickerAliases()
            .FirstOrDefaultAsync(a => a.Ticker == normalized);
        if (existing != null)
        {
            if (existing.EquityIssuerId == commonStock.Id)
            {
                return null;
            }
            _commonStockRepository.DeleteTickerAlias(existing);
        }

        return _commonStockRepository.AddTickerAlias(
            new EquityIssuerTickerAlias { EquityIssuerId = commonStock.Id, Ticker = normalized }
        );
    }

    // The month readers take a recorded year end as: its own, or December for an early-January one.
    private static int MonthAsRead(int month, int? day) =>
        month == 1 ? FiscalCalendar.YearEndOnMonthGrid(month, day).Month : month;

    /// <summary>
    /// Sets the company's fiscal year-end (month 1-12, optional day 1-31),
    /// stored in its recorded form (<see cref="FiscalCalendar.RecordedYearEnd"/>). A
    /// no-op change persists nothing; a change of an already recorded month is stamped, since
    /// everything labelled under the old month has to be labelled again. A year end that was read
    /// from the annual reports is a recorded one from here on, whatever date is stated, one read from them since
    /// <paramref name="commonStock"/> was loaded included. Saves directly via the
    /// repository — like <see cref="SetCusip"/>, this mutates non-key fields and must not
    /// re-run the full ticker/CIK uniqueness validation.
    /// </summary>
    public Task SetFiscalYearEnd(EquityIssuer commonStock, int month, int? day) =>
        WriteFiscalYearEnd(commonStock, month, day, fillOnly: false);

    /// <summary>
    /// Records a missing or recovered fiscal year end. A recorded month takes precedence even if
    /// another writer set it after this issuer was loaded.
    /// </summary>
    public Task FillFiscalYearEnd(EquityIssuer commonStock, int month, int? day) =>
        WriteFiscalYearEnd(commonStock, month, day, fillOnly: true);

    private async Task WriteFiscalYearEnd(
        EquityIssuer commonStock,
        int month,
        int? day,
        bool fillOnly
    )
    {
        ArgumentNullException.ThrowIfNull(commonStock);

        if (month is < 1 or > 12)
        {
            throw new DomainValidationException(
                $"Fiscal year-end month must be between 1 and 12, got {month}"
            );
        }

        if (day is < 1 or > 31)
        {
            throw new DomainValidationException(
                $"Fiscal year-end day must be between 1 and 31, got {day}"
            );
        }

        if (day is not null && day > DateTime.DaysInMonth(2000, month))
        {
            throw new DomainValidationException($"Day {day} is invalid for month {month}");
        }

        (month, day) = FiscalCalendar.RecordedYearEnd(month, day);
        if (ShouldSkipWrite())
        {
            return;
        }

        await using var transaction = await _commonStockRepository.BeginFiscalYearEndWrite(
            commonStock
        );
        if (ShouldSkipWrite())
        {
            return;
        }

        var fromReports = commonStock.FiscalYearEndFromReports;
        if (commonStock.FiscalYearEndMonth is { } recorded)
        {
            // An early-January year end reads as December, so a move between the two changes
            // no label.
            var before = MonthAsRead(recorded, commonStock.FiscalYearEndDay);
            if (before != MonthAsRead(month, day))
            {
                commonStock.FiscalYearEndMonthChangedAt = DateTime.UtcNow;
                commonStock.FiscalYearEndMonthBeforeChange = before;
            }
            else if (fromReports)
            {
                // No label moves with the month, so the stamp stays: as-reported statements parsed before the
                // year end was filled in still wait for it. The month it replaces ends the reports' reading.
                commonStock.FiscalYearEndMonthBeforeChange = before;
            }
        }

        commonStock.FiscalYearEndMonth = month;
        commonStock.FiscalYearEndDay = day;
        await _commonStockRepository.SaveChanges();
        if (transaction != null)
        {
            await transaction.CommitAsync();
        }

        // The same year end is news where the stored one was only read from the annual reports.
        bool ShouldSkipWrite() =>
            commonStock.FiscalYearEndMonth is { } recorded
            && !commonStock.FiscalYearEndFromReports
            && (fillOnly || recorded == month && commonStock.FiscalYearEndDay == day);
    }

    /// <summary>
    /// Sets the company's SEC classification — the submissions <c>sic</c> code and
    /// <c>entityType</c> — used to tell operating companies apart from pooled
    /// investment vehicles. Blank values are normalised to null so a missing SIC
    /// stays eligible for a later refill rather than masquerading as classified. A
    /// no-op change persists nothing. Saves directly via the repository — like
    /// <see cref="SetFiscalYearEnd"/>, this mutates non-key fields and must not
    /// re-run the full ticker/CIK uniqueness validation.
    /// </summary>
    public async Task SetSecClassification(EquityIssuer commonStock, string sic, string entityType)
    {
        ArgumentNullException.ThrowIfNull(commonStock);

        var normalizedSic = string.IsNullOrWhiteSpace(sic) ? null : sic.Trim();
        var normalizedEntityType = string.IsNullOrWhiteSpace(entityType) ? null : entityType.Trim();

        if (commonStock.Sic == normalizedSic && commonStock.EntityType == normalizedEntityType)
        {
            return;
        }

        commonStock.Sic = normalizedSic;
        commonStock.EntityType = normalizedEntityType;
        await _commonStockRepository.SaveChanges();
    }

    /// <summary>
    /// Sets what EDGAR's submissions header and filing index say about the registrant: the
    /// incorporation and business-address codes and the periodic-report file number mirror
    /// the current header (blank normalises to null), while the business development company
    /// election and withdrawal dates only ever move forward, so an old election that drops
    /// out of the recent-filings list is never forgotten. A null history-read or profile-read
    /// date keeps the stored one. Saves directly, like <see cref="SetSecClassification"/>.
    /// </summary>
    public async Task SetSecRegistrantProfile(
        EquityIssuer commonStock,
        string stateOfIncorporation,
        string businessStateOrCountry,
        string periodicReportFileNumber,
        DateOnly? bdcElectionFiledOn,
        DateOnly? bdcWithdrawalFiledOn,
        DateOnly? bdcHistoryReadOn,
        DateOnly? profileReadOn
    )
    {
        ArgumentNullException.ThrowIfNull(commonStock);

        var incorporation = NullIfBlank(stateOfIncorporation);
        var businessAddress = NullIfBlank(businessStateOrCountry);
        var fileNumber = NullIfBlank(periodicReportFileNumber);
        var election = Later(commonStock.BdcElectionFiledOn, bdcElectionFiledOn);
        var withdrawal = Later(commonStock.BdcWithdrawalFiledOn, bdcWithdrawalFiledOn);
        var historyReadOn = bdcHistoryReadOn ?? commonStock.BdcHistoryReadOn;
        var readOn = profileReadOn ?? commonStock.SecRegistrantProfileReadOn;

        if (
            commonStock.StateOfIncorporation == incorporation
            && commonStock.BusinessStateOrCountry == businessAddress
            && commonStock.PeriodicReportFileNumber == fileNumber
            && commonStock.BdcElectionFiledOn == election
            && commonStock.BdcWithdrawalFiledOn == withdrawal
            && commonStock.BdcHistoryReadOn == historyReadOn
            && commonStock.SecRegistrantProfileReadOn == readOn
        )
        {
            return;
        }

        commonStock.StateOfIncorporation = incorporation;
        commonStock.BusinessStateOrCountry = businessAddress;
        commonStock.PeriodicReportFileNumber = fileNumber;
        commonStock.BdcElectionFiledOn = election;
        commonStock.BdcWithdrawalFiledOn = withdrawal;
        commonStock.BdcHistoryReadOn = historyReadOn;
        commonStock.SecRegistrantProfileReadOn = readOn;
        await _commonStockRepository.SaveChanges();

        static string NullIfBlank(string value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        static DateOnly? Later(DateOnly? stored, DateOnly? observed) =>
            stored is { } s && observed is { } o ? (s > o ? s : o) : stored ?? observed;
    }

    public async Task<EquityIssuer> Create(EquityIssuer commonStock)
    {
        ValidateValues(commonStock);
        await using var transaction = await _commonStockRepository.BeginDirectoryIdentityWrite();
        await ValidateCommonStock(commonStock, true);
        _commonStockRepository.Add(commonStock);
        await _commonStockRepository.SaveChanges();
        if (transaction != null)
            await transaction.CommitAsync();
        return commonStock;
    }

    public async Task<EquityIssuer> Update(EquityIssuer commonStock)
    {
        ValidateValues(commonStock);
        await using var transaction = await _commonStockRepository.BeginDirectoryIdentityWrite();
        await _commonStockRepository.LockIssuerForDirectoryWrite(commonStock.Id);
        await ValidateCommonStock(commonStock, false);
        await _commonStockRepository.SaveChanges();
        if (transaction != null)
            await transaction.CommitAsync();
        return commonStock;
    }

    private async Task ValidateCommonStock(EquityIssuer commonStock, bool isInsert)
    {
        ValidateValues(commonStock);
        var primary = UsEquityDirectory.MainLine(commonStock);
        if (primary?.MarketCountryCode == "US")
        {
            var existing = await _commonStockRepository.GetPrimaryUsByTicker(primary.Ticker);
            if (existing != null && (isInsert || existing.Id != commonStock.Id))
                throw new DomainValidationException(
                    $"Issuer with ticker {primary.Ticker} already exists"
                );
        }
        if (commonStock.Cik != null)
        {
            var existing = await _commonStockRepository.GetByCik(commonStock.Cik);
            if (existing != null && (isInsert || existing.Id != commonStock.Id))
                throw new DomainValidationException(
                    $"Issuer with cik {commonStock.Cik} already exists"
                );
        }
    }

    private static void ValidateValues(EquityIssuer commonStock)
    {
        ArgumentNullException.ThrowIfNull(commonStock);

        RequireNonBlank(commonStock.Name, "Name");
        if (commonStock.Cik != null)
            RequireNonBlank(commonStock.Cik, "Cik");
        foreach (var security in commonStock.Securities)
        {
            if (security.MarketCapitalization < 0)
                throw new DomainValidationException("MarketCapitalization cannot be negative");
            if (security.SharesOutstanding < 0)
                throw new DomainValidationException("SharesOutStanding cannot be negative");
            foreach (var listing in security.Listings)
                RequireNonBlank(listing.Ticker, "Ticker");
        }
    }

    private static void RequireNonBlank(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainValidationException($"{name} is required");
        }
    }
}
