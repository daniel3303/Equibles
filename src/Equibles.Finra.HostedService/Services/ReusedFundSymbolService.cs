using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Contracts;
using Equibles.Finra.HostedService.Models;
using Equibles.Finra.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Finra.HostedService.Services;

/// <summary>
/// Takes the rows a fund listing carries from the company that used its ticker before it off that
/// listing. The FINRA and fails-to-deliver imports map today's symbols onto every historical file, so
/// a fund is filed the history of its ticker's earlier user, often a company the database does not
/// know. The fund's first stored price says where its own history starts. Earlier rows move to the
/// earlier company's listing when the fails archive proves which one held the symbol on their date,
/// and are withdrawn otherwise (<see cref="FundSymbolStartRule"/>).
/// </summary>
[Service]
public class ReusedFundSymbolService
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly EquityIssuerRepository _issuers;
    private readonly BackfillStateRepository _backfillStates;
    private readonly FinraImportPartitionRepository _partitions;
    private readonly FinraListingCoverageRepository _coverage;
    private readonly ShortInterestSettlementRepository _settlements;
    private readonly ListingSymbolStartDeriver _symbolStarts;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ReusedFundSymbolService> _logger;
    private readonly bool _acts;
    private readonly IReadOnlyList<IEarlySymbolRows> _datasets;

    public ReusedFundSymbolService(
        EquiblesFinancialDbContext dbContext,
        EquityIssuerRepository issuers,
        BackfillStateRepository backfillStates,
        FinraImportPartitionRepository partitions,
        FinraListingCoverageRepository coverage,
        ShortInterestSettlementRepository settlements,
        ListingSymbolStartDeriver symbolStarts,
        TimeProvider timeProvider,
        IOptions<WorkerOptions> workerOptions,
        ILogger<ReusedFundSymbolService> logger
    )
    {
        _dbContext = dbContext;
        _issuers = issuers;
        _backfillStates = backfillStates;
        _partitions = partitions;
        _coverage = coverage;
        _settlements = settlements;
        _symbolStarts = symbolStarts;
        _timeProvider = timeProvider;
        _logger = logger;
        _acts = workerOptions.Value.ReconcileReusedFundSymbols;
        _datasets =
        [
            new EarlySymbolRows<DailyShortVolume>(
                dbContext,
                "daily short-volume",
                nameof(DailyShortVolume.Date),
                1,
                (left, right) =>
                    left.ShortVolume == right.ShortVolume
                    && left.ShortExemptVolume == right.ShortExemptVolume
                    && left.TotalVolume == right.TotalVolume
                    && left.Market == right.Market
            ),
            new EarlySymbolRows<ShortInterest>(
                dbContext,
                "short-interest",
                nameof(ShortInterest.SettlementDate),
                1,
                (left, right) =>
                    left.CurrentShortPosition == right.CurrentShortPosition
                    && left.PreviousShortPosition == right.PreviousShortPosition
                    && left.ChangeInShortPosition == right.ChangeInShortPosition
                    && left.AverageDailyVolume == right.AverageDailyVolume
                    && left.DaysToCover == right.DaysToCover
                    // Null says the flag was not read when the row was stored, not that it differs.
                    && (
                        left.SplitInCycle == null
                        || right.SplitInCycle == null
                        || left.SplitInCycle == right.SplitInCycle
                    ),
                // The import leaves a row with an extension to the writer that owns its dated evidence,
                // and could not file it again.
                row => row.OtcExtensionId == null,
                settlements.Record
            ),
            new EarlySymbolRows<OffExchangeVolume>(
                dbContext,
                "weekly off-exchange",
                nameof(OffExchangeVolume.WeekStartDate),
                7,
                (left, right) =>
                    left.AtsVolume == right.AtsVolume
                    && left.AtsTradeCount == right.AtsTradeCount
                    && left.NonAtsOtcVolume == right.NonAtsOtcVolume
                    && left.NonAtsOtcTradeCount == right.NonAtsOtcTradeCount
            ),
            new EarlySymbolRows<FailToDeliver>(
                dbContext,
                "fails-to-deliver",
                nameof(FailToDeliver.SettlementDate),
                1,
                (left, right) => left.Quantity == right.Quantity && left.Price == right.Price
            ),
        ];
    }

    /// <summary>
    /// Re-derives every fund start, then moves or withdraws the rows dated before each confirmed one.
    /// With <see cref="WorkerOptions.ReconcileReusedFundSymbols"/> off, only the starts are written and
    /// the rest is logged.
    /// </summary>
    /// <returns>The number of fund listings with a recorded start.</returns>
    public async Task<int> Refresh(CancellationToken cancellationToken)
    {
        await RefreshStarts(cancellationToken);
        return await ReconcileRows(cancellationToken);
    }

    /// <summary>
    /// The fund starts whose earlier rows may still move, so no other rule may withdraw them first:
    /// not recorded yet or with an outdated first price, unconfirmed, waiting for the fails archive or
    /// for the listing the rows go to, not acting yet, or left by a pass that failed. A contradicted start is none: its rows never move, and waiting for it would never end. None while
    /// the setting is off.
    /// </summary>
    public async Task<IReadOnlySet<(Guid EquityListingId, string Ticker)>> LoadWaiting(
        CancellationToken cancellationToken
    )
    {
        if (!_acts)
            return new HashSet<(Guid, string)>();
        var starts = await _dbContext
            .Set<EquityListingFundSymbolStart>()
            .Select(start => new
            {
                start.EquityListingId,
                start.Ticker,
                start.FirstTradedOn,
                start.ConfirmedAt,
            })
            .ToListAsync(cancellationToken);
        var archiveRead = await FailsArchive.IsSettlementSweepComplete(
            _dbContext,
            cancellationToken
        );
        var waiting = starts
            .Where(start => !archiveRead || start.ConfirmedAt == null)
            .Select(start => (start.EquityListingId, start.Ticker))
            .ToHashSet();
        // A pass that failed before it stored a start, or a changed one, must not cost the fund rows.
        var recorded = starts.ToDictionary(
            start => (start.EquityListingId, start.Ticker),
            start => start.FirstTradedOn
        );
        foreach (
            var day in await ReusedSymbolClaims
                .QueryFundFirstTradingDays(_dbContext)
                .ToListAsync(cancellationToken)
        )
        {
            var key = (day.EquityListingId, day.Ticker);
            if (
                !recorded.TryGetValue(key, out var firstTradedOn)
                || firstTradedOn != day.FirstTradedOn
            )
                waiting.Add(key);
        }
        if (archiveRead)
            waiting.UnionWith(
                (await LoadStandingWithEarlyRows(cancellationToken)).WithEarlyRows.Select(Key)
            );
        return waiting;
    }

    /// <summary>
    /// Records the settlements about to lose rows, so the short-interest import can return to one left
    /// without any. Nothing while the setting is off.
    /// </summary>
    public async Task RecordSettlements(
        IQueryable<DateOnly> settlementDates,
        CancellationToken cancellationToken
    )
    {
        if (_acts)
            await _settlements.Record(
                await settlementDates.Distinct().ToListAsync(cancellationToken),
                cancellationToken
            );
    }

    private static (Guid EquityListingId, string Ticker) Key(EquityListingFundSymbolStart start) =>
        (start.EquityListingId, start.Ticker);

    private async Task RefreshStarts(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        // Read under the directory lock: a merge or a delisting committed in between would leave a start
        // for a listing that no longer is that fund's.
        await using var transaction = await _issuers.BeginDirectoryIdentityHold(cancellationToken);
        var found = (
            await ReusedSymbolClaims
                .QueryFundFirstTradingDays(_dbContext)
                .ToListAsync(cancellationToken)
        ).ToDictionary(day => (day.EquityListingId, day.Ticker), day => day.FirstTradedOn);
        // Written once at the end, in order: the fails import locks several of these rows too.
        var failsFloors = new Dictionary<string, DateTime>();
        var stored = await _dbContext
            .Set<EquityListingFundSymbolStart>()
            .ToListAsync(cancellationToken);
        var kept = new List<EquityListingFundSymbolStart>();
        foreach (var start in stored)
        {
            if (!found.Remove(Key(start), out var firstTradedOn))
            {
                await Lift(start, now, failsFloors, cancellationToken);
                continue;
            }
            kept.Add(start);
            if (start.FirstTradedOn == firstTradedOn)
            {
                start.ConfirmedAt ??= now;
                continue;
            }
            // OwedBefore and WithdrawnFrom stay: what the old value kept from the fund is still owed.
            start.FirstTradedOn = firstTradedOn;
            start.StartsOn = FundSymbolStartRule.StartsOn(firstTradedOn);
            start.RecordedAt = now;
            start.ConfirmedAt = null;
        }
        if (_acts)
            await SettleOwedDates(kept, now, failsFloors, cancellationToken);
        foreach (var ((listingId, ticker), firstTradedOn) in found)
            _dbContext.Add(
                new EquityListingFundSymbolStart
                {
                    EquityListingId = listingId,
                    Ticker = ticker,
                    FirstTradedOn = firstTradedOn,
                    StartsOn = FundSymbolStartRule.StartsOn(firstTradedOn),
                    RecordedAt = now,
                }
            );
        await _dbContext.SaveChangesAsync(cancellationToken);
        await _backfillStates.LowerFloors(failsFloors, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        _dbContext.ChangeTracker.Clear();
    }

    // Dates that are the fund's own again sit under complete import markers, so each is reopened as
    // soon as no start covers it, confirmed or not. A contradicted start covers only what comes before
    // the contradicting numbers. Every start is settled on every refresh, since its value may have
    // changed while the setting was off. Rows already moved stay where they are.
    private async Task SettleOwedDates(
        IReadOnlyCollection<EquityListingFundSymbolStart> starts,
        DateTime now,
        Dictionary<string, DateTime> failsFloors,
        CancellationToken cancellationToken
    )
    {
        var spans = await FundSymbolStarts.LoadSpans(_dbContext, starts, cancellationToken);
        foreach (var start in starts)
        {
            var contradictedFrom =
                start.ConfirmedAt == null
                    ? null
                    : FundSymbolStartRule.ContradictedFrom(
                        start.StartsOn,
                        spans[TickerNormalizer.ArchiveSymbol(start.Ticker)]
                    );
            var coveredBefore = contradictedFrom ?? start.StartsOn;
            if (start.OwedBefore is { } owedBefore && coveredBefore < owedBefore)
            {
                await Reopen(start, coveredBefore, owedBefore, now, failsFloors, cancellationToken);
                start.OwedBefore = coveredBefore;
            }
            // Only a start that may act extends the record: one still unconfirmed or contradicted
            // refuses no date.
            if (start.ConfirmedAt != null && contradictedFrom == null)
                start.OwedBefore = start.StartsOn;
        }
    }

    // A listing that stopped qualifying gets back the dates from the first withdrawn one: dates only the
    // guard refused, which never had a stored row, stay unread. While the setting is off nothing may be
    // reopened, so a start that owes dates stays, unconfirmed: it can then refuse none before it pays.
    private async Task Lift(
        EquityListingFundSymbolStart start,
        DateTime now,
        Dictionary<string, DateTime> failsFloors,
        CancellationToken cancellationToken
    )
    {
        if (
            start.WithdrawnFrom is { } withdrawnFrom
            && start.OwedBefore is { } owedBefore
            && withdrawnFrom < owedBefore
        )
        {
            if (!_acts)
            {
                start.ConfirmedAt = null;
                return;
            }
            await Reopen(start, withdrawnFrom, owedBefore, now, failsFloors, cancellationToken);
        }
        _dbContext.Remove(start);
    }

    private async Task Reopen(
        EquityListingFundSymbolStart start,
        DateOnly from,
        DateOnly before,
        DateTime now,
        Dictionary<string, DateTime> failsFloors,
        CancellationToken cancellationToken
    )
    {
        var through = before.AddDays(-1);
        await SymbolStartPartitions.Owe(
            _coverage,
            start.EquityListingId,
            start.Ticker,
            from,
            through,
            now,
            cancellationToken
        );
        var reopened = await SymbolStartPartitions.ReopenFiltered(
            _partitions,
            from,
            through,
            cancellationToken
        );
        var name = FailsArchive.SkippedTickerPrefix + start.Ticker;
        var floor = FailsArchive.FrontierOf(FailsArchive.GetFileNames(from)[0]);
        if (!failsFloors.TryGetValue(name, out var earlier) || floor < earlier)
            failsFloors[name] = floor;
        _logger.LogInformation(
            "Fund start {StartsOn} of {Ticker} on listing {ListingId} moved, lifted or is contradicted; marked {From}..{Through} owed, reopened {Count} filtered partitions and the fails archive from the first",
            start.StartsOn,
            start.Ticker,
            start.EquityListingId,
            from,
            through,
            reopened
        );
    }

    private async Task<int> ReconcileRows(CancellationToken cancellationToken)
    {
        var recorded = await _dbContext
            .Set<EquityListingFundSymbolStart>()
            .CountAsync(cancellationToken);
        var confirmed = await _dbContext
            .Set<EquityListingFundSymbolStart>()
            .CountAsync(start => start.ConfirmedAt != null, cancellationToken);
        var (standing, withEarlyRows) = await LoadStandingWithEarlyRows(cancellationToken);
        var archiveRead = await FailsArchive.IsSettlementSweepComplete(
            _dbContext,
            cancellationToken
        );
        var totals = new EarlySymbolRowCounts();
        var changed = 0;
        foreach (var start in archiveRead ? withEarlyRows : [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A preview shows what a start would do, so it needs no record of owed dates.
            var datasets = _acts
                ? await Act(start, cancellationToken)
                : await Preview(start, cancellationToken);
            if (datasets.Count == 0)
                continue;
            changed++;
            foreach (var counts in datasets)
            {
                if (counts.Early > 0 || counts.Excluded > 0)
                    Log(start, counts);
                totals = Sum(totals, counts);
            }
        }
        _logger.LogInformation(
            "Reused fund symbols ({Mode}): {Listings} listings with early rows, {Early} early rows, {Moved} moved, {Withdrawn} withdrawn, {Identical} identical and {Conflicting} conflicting collisions, {Undecided} waiting for the earlier listing, {Excluded} excluded, {HullOnly} movable by a single hull only; {Contradicted} listings contradicted, {Waiting} waiting for the fails archive, {Unconfirmed} unconfirmed",
            _acts ? "done" : "would do",
            changed,
            totals.Early,
            totals.Moved,
            totals.Withdrawn,
            totals.IdenticalCollisions,
            totals.ConflictingCollisions,
            totals.Waiting,
            totals.Excluded,
            totals.MovableByHullOnly,
            confirmed - standing,
            archiveRead ? 0 : standing,
            recorded - confirmed
        );
        return recorded;
    }

    private async Task<(
        int Standing,
        List<EquityListingFundSymbolStart> WithEarlyRows
    )> LoadStandingWithEarlyRows(CancellationToken cancellationToken)
    {
        var standing = await FundSymbolStarts.LoadStanding(_dbContext, cancellationToken);
        var early = new HashSet<(Guid, string)>();
        foreach (var dataset in _datasets)
            early.UnionWith(await dataset.WithEarlyRows(cancellationToken));
        return (standing.Count, standing.Where(start => early.Contains(Key(start))).ToList());
    }

    private async Task<List<EarlySymbolRowCounts>> Preview(
        EquityListingFundSymbolStart start,
        CancellationToken cancellationToken
    ) =>
        await Plan(start, cancellationToken) is { } plan
            ? await Reconcile(plan, write: false, cancellationToken)
            : [];

    // The directory lock keeps the earlier company's listings still, the CUSIP identity lock its
    // numbers, and the issuer rows the writers that hold only those; taken in the order every writer
    // of several takes them. The first plan only says which issuers to lock: everything is read again
    // under the locks, and a listing whose earlier company changed meanwhile waits for the next pass.
    private async Task<List<EarlySymbolRowCounts>> Act(
        EquityListingFundSymbolStart start,
        CancellationToken cancellationToken
    )
    {
        // A row taken before its date is recorded as owed could not be returned.
        if (
            !FundSymbolStarts.IsRecorded(start)
            || await Plan(start, cancellationToken) is not { } expected
        )
            return [];
        await using var transaction = await _issuers.BeginDirectoryIdentityHold(cancellationToken);
        await _issuers.BeginCusipIdentityWrite(cancellationToken);
        List<Guid> issuerIds = [expected.FundIssuerId];
        if (expected.EarlierIssuerId is { } earlierIssuerId)
            issuerIds.Add(earlierIssuerId);
        await _issuers.LockIssuersForNoKeyUpdate(issuerIds, cancellationToken);
        var current = await _dbContext
            .Set<EquityListingFundSymbolStart>()
            .SingleOrDefaultAsync(
                row =>
                    row.EquityListingId == start.EquityListingId
                    && row.Ticker == start.Ticker
                    && row.ConfirmedAt != null,
                cancellationToken
            );
        if (
            current == null
            || !FundSymbolStarts.IsRecorded(current)
            || !await FailsArchive.IsSettlementSweepComplete(_dbContext, cancellationToken)
            || await Plan(current, cancellationToken) is not { } plan
            || plan.FundIssuerId != expected.FundIssuerId
            || plan.EarlierIssuerId != expected.EarlierIssuerId
        )
            return [];

        var datasets = await Reconcile(plan, write: true, cancellationToken);
        var total = datasets.Aggregate(new EarlySymbolRowCounts(), Sum);
        if (total.Taken > 0)
        {
            if (!(current.WithdrawnFrom <= total.FirstTakenOn))
                current.WithdrawnFrom = total.FirstTakenOn;
            current.MovedRows = total.Moved;
            current.WithdrawnRows = total.Withdrawn;
            current.IdenticalCollisions = total.IdenticalCollisions;
            current.ConflictingCollisions = total.ConflictingCollisions;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        _dbContext.ChangeTracker.Clear();
        return datasets;
    }

    // Null when the start no longer stands: the listing stopped qualifying, its first price changed,
    // or a number's settlement dates contradict it.
    private async Task<FundSymbolRowPlan> Plan(
        EquityListingFundSymbolStart start,
        CancellationToken cancellationToken
    )
    {
        var fund = await ReusedSymbolClaims
            .QueryFundFirstTradingDays(_dbContext)
            .SingleOrDefaultAsync(
                day =>
                    day.EquityListingId == start.EquityListingId
                    && day.Ticker == start.Ticker
                    && day.FirstTradedOn == start.FirstTradedOn,
                cancellationToken
            );
        if (fund == null)
            return null;
        var symbol = TickerNormalizer.ArchiveSymbol(start.Ticker);
        var spans = await _dbContext
            .Set<FailToDeliverCusipSpan>()
            .AsNoTracking()
            .Where(span => span.Symbol == symbol)
            .ToListAsync(cancellationToken);
        if (FundSymbolStartRule.IsContradicted(start.StartsOn, spans))
            return null;

        var earlierSpans = FundSymbolStartRule.EarlierSpans(start.StartsOn, spans);
        var earlierIssuerId = FundSymbolStartRule.EarlierIssuer(
            fund.EquityIssuerId,
            earlierSpans,
            await LoadIssuersByCusip(earlierSpans, cancellationToken)
        );
        Guid? targetListingId = null;
        if (earlierIssuerId is { } issuerId)
        {
            var listings = await _dbContext
                .Set<EquityListing>()
                .Where(listing =>
                    listing.MarketCountryCode == "US" && listing.Security.EquityIssuerId == issuerId
                )
                .Select(listing => new { listing.Id, listing.Ticker })
                .ToListAsync(cancellationToken);
            targetListingId = FundSymbolStartRule.TargetListing(
                start.Ticker,
                listings.Select(listing => (listing.Id, listing.Ticker))
            );
        }
        return new FundSymbolRowPlan(
            start.EquityListingId,
            fund.EquityIssuerId,
            start.Ticker,
            start.StartsOn,
            earlierIssuerId,
            targetListingId,
            earlierSpans,
            targetListingId is { } destination
                ? await LoadDestinationStarts(destination, start.Ticker, spans, cancellationToken)
                : new DestinationStarts()
        );
    }

    // The listing's fund start and its cover-page starts, each as the pass or the refresh that owns it
    // would find it now.
    private async Task<DestinationStarts> LoadDestinationStarts(
        Guid listingId,
        string ticker,
        IReadOnlyCollection<FailToDeliverCusipSpan> spans,
        CancellationToken cancellationToken
    )
    {
        var live = await ReusedSymbolClaims
            .QueryFundFirstTradingDays(_dbContext)
            .SingleOrDefaultAsync(
                day => day.EquityListingId == listingId && day.Ticker == ticker,
                cancellationToken
            );
        var fundStart = await _dbContext
            .Set<EquityListingFundSymbolStart>()
            .AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.EquityListingId == listingId && row.Ticker == ticker,
                cancellationToken
            );
        if (live?.FirstTradedOn != fundStart?.FirstTradedOn || fundStart is { ConfirmedAt: null })
            return new DestinationStarts(IsUndecided: true);
        // The symbol is the same, so the spans are too; a contradicted start refuses nothing.
        var admitsFrom =
            fundStart == null || FundSymbolStartRule.IsContradicted(fundStart.StartsOn, spans)
                ? (DateOnly?)null
                : fundStart.StartsOn;

        var identity = TickerNormalizer.NormalizeIdentity(ticker);
        var recorded = (
            await _dbContext
                .Set<EquityListingSymbolStart>()
                .AsNoTracking()
                .Where(row => row.EquityListingId == listingId)
                .ToListAsync(cancellationToken)
        ).ToDictionary(row => (row.EquityListingId, row.Ticker));
        var derived = await _symbolStarts.Derive(
            recorded
                .Where(entry =>
                    entry.Value.EvidenceSource == ListingSymbolStartService.EvidenceSource
                )
                .ToDictionary(),
            listingId,
            cancellationToken
        );
        DateOnly? undecidedBefore = null;
        foreach (
            var key in recorded
                .Keys.Union(derived.Keys)
                .Where(key => TickerNormalizer.NormalizeIdentity(key.Item2) == identity)
        )
        {
            var row = recorded.GetValueOrDefault(key);
            var supported = derived.GetValueOrDefault(key)?.Derivation.StartsOn;
            // One the next refresh would find unchanged holds, and so does one of another source.
            if (
                row != null
                && (
                    row.StartsOn == supported
                    || row.EvidenceSource != ListingSymbolStartService.EvidenceSource
                )
            )
                admitsFrom = Later(admitsFrom, row.StartsOn);
            else
                undecidedBefore = Later(Later(undecidedBefore, row?.StartsOn), supported);
        }
        return new DestinationStarts(AdmitsFrom: admitsFrom, UndecidedBefore: undecidedBefore);
    }

    private static DateOnly? Later(DateOnly? left, DateOnly? right) =>
        left == null || right > left ? right : left;

    private async Task<ILookup<string, Guid>> LoadIssuersByCusip(
        IEnumerable<FailToDeliverCusipSpan> spans,
        CancellationToken cancellationToken
    )
    {
        var cusips = spans.Select(span => span.Cusip).Distinct().ToList();
        var claims = await _dbContext
            .Set<EquitySecurity>()
            .Where(security => security.Cusip != null && cusips.Contains(security.Cusip.ToUpper()))
            .Select(security => new { Cusip = security.Cusip.ToUpper(), security.EquityIssuerId })
            .Concat(
                _dbContext
                    .Set<EquityIssuerCusipAlias>()
                    .Where(alias => cusips.Contains(alias.Cusip.ToUpper()))
                    .Select(alias => new { Cusip = alias.Cusip.ToUpper(), alias.EquityIssuerId })
            )
            .ToListAsync(cancellationToken);
        return claims.ToLookup(
            claim => claim.Cusip,
            claim => claim.EquityIssuerId,
            StringComparer.Ordinal
        );
    }

    private async Task<List<EarlySymbolRowCounts>> Reconcile(
        FundSymbolRowPlan plan,
        bool write,
        CancellationToken cancellationToken
    )
    {
        var datasets = new List<EarlySymbolRowCounts>();
        foreach (var dataset in _datasets)
            datasets.Add(await dataset.Reconcile(plan, write, cancellationToken));
        return datasets;
    }

    private void Log(EquityListingFundSymbolStart start, EarlySymbolRowCounts counts) =>
        _logger.LogInformation(
            "Reused fund symbol {Ticker} on listing {ListingId} before {StartsOn} ({Mode}), {Dataset}: {Early} early rows, {Moved} moved, {Withdrawn} withdrawn, {Identical} identical and {Conflicting} conflicting collisions, {Undecided} waiting for the earlier listing, {Excluded} excluded, {HullOnly} movable by a single hull only",
            start.Ticker,
            start.EquityListingId,
            start.StartsOn,
            _acts ? "done" : "would do",
            counts.Dataset,
            counts.Early,
            counts.Moved,
            counts.Withdrawn,
            counts.IdenticalCollisions,
            counts.ConflictingCollisions,
            counts.Waiting,
            counts.Excluded,
            counts.MovableByHullOnly
        );

    private static EarlySymbolRowCounts Sum(
        EarlySymbolRowCounts left,
        EarlySymbolRowCounts right
    ) =>
        new()
        {
            Early = left.Early + right.Early,
            Moved = left.Moved + right.Moved,
            Withdrawn = left.Withdrawn + right.Withdrawn,
            Waiting = left.Waiting + right.Waiting,
            IdenticalCollisions = left.IdenticalCollisions + right.IdenticalCollisions,
            ConflictingCollisions = left.ConflictingCollisions + right.ConflictingCollisions,
            Excluded = left.Excluded + right.Excluded,
            MovableByHullOnly = left.MovableByHullOnly + right.MovableByHullOnly,
            FirstTakenOn =
                left.FirstTakenOn is { } first && !(right.FirstTakenOn < first)
                    ? first
                    : right.FirstTakenOn,
        };
}
