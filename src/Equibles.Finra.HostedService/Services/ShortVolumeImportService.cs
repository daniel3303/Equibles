using System.Net;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.AutoWiring;
using Equibles.Core.Calendars;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Finra.HostedService.Services;

[Service]
public class ShortVolumeImportService
{
    // v2: v1 partitions were imported through a case-insensitive ticker map that folded
    // FINRA's lowercase preferred/when-issued symbols onto common tickers (TpC summed into
    // TPC) — the aggregates are corrupt wherever a case-variant sibling traded. The bump
    // orphans every v1 marker, so CandidateDates re-imports the full history newest-first
    // (bounded per cycle) and the upsert REPLACES the corrupted sums.
    // v3 carries exact listing identity, so ETF and other reference tickers no longer collapse
    // into the filer's primary row. The new partition key replays the bounded history.
    public const string Dataset = "daily-short-volume-files-v3";
    internal static readonly DateOnly FirstConsolidatedFileDate = new(2018, 8, 1);
    private const int CorrectionLookbackDays = 7;
    private static readonly TimeSpan RecentPartitionRefreshInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan MaxDrainDuration = TimeSpan.FromMinutes(90);
    private static readonly TimeSpan EveningWindowLeadBuffer = TimeSpan.FromMinutes(15);

    private enum DayImportOutcome
    {
        Succeeded,
        TransportError,
        Failed,
    }

    private sealed record AttributionConflict(
        Guid EquityListingId,
        string StoredTicker,
        string IncomingTicker
    );

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ShortVolumeImportService> _logger;
    private readonly IFinraClient _finraClient;
    private readonly TickerMapService _tickerMapService;
    private readonly ErrorReporter _errorReporter;
    private readonly WorkerOptions _workerOptions;
    private readonly FinraScraperOptions _finraOptions;
    private readonly FinraImportPartitionTracker _partitionTracker;
    private readonly TimeProvider _timeProvider;

    public ShortVolumeImportService(
        IServiceScopeFactory scopeFactory,
        ILogger<ShortVolumeImportService> logger,
        IFinraClient finraClient,
        TickerMapService tickerMapService,
        ErrorReporter errorReporter,
        IOptions<WorkerOptions> workerOptions,
        IOptions<FinraScraperOptions> finraOptions,
        FinraImportPartitionTracker partitionTracker,
        TimeProvider timeProvider
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _finraClient = finraClient;
        _tickerMapService = tickerMapService;
        _errorReporter = errorReporter;
        _workerOptions = workerOptions.Value;
        _finraOptions = finraOptions.Value;
        _partitionTracker = partitionTracker;
        _timeProvider = timeProvider;
    }

    public async Task<bool> IsDateCompleted(DateOnly date, CancellationToken cancellationToken)
    {
        if (!FinraImportScope.IsFiltered(_workerOptions.TickersToSync))
            return await _partitionTracker.IsCompleted(
                Dataset,
                FinraImportScope.WholeUniverseKey,
                date,
                cancellationToken
            );

        var tickerMap = await BuildTickerMap(cancellationToken);
        if (tickerMap.Count == 0)
            return false;

        var scopeKey = FinraImportScope.ResolveListingImportScope(
            tickerMap,
            _workerOptions.TickersToSync
        );
        return await _partitionTracker.IsCompleted(Dataset, scopeKey, date, cancellationToken);
    }

    /// <summary>
    /// Adopts legacy <c>all</c> and <c>listings:*</c> partitions onto
    /// <see cref="FinraImportScope.WholeUniverseKey"/> when any remain unadopted. No-op with zero
    /// ticker-map queries once adopted.
    /// </summary>
    public async Task EnsureAdoptedIfLegacyExists(CancellationToken cancellationToken)
    {
        if (FinraImportScope.IsFiltered(_workerOptions.TickersToSync))
            return;

        var floor = ResolveFloor();
        var now = _timeProvider.GetUtcNow();
        var endDate = UsMarketCalendar.EasternDate(now);
        if (floor > endDate)
            return;

        using (var checkScope = _scopeFactory.CreateScope())
        {
            var partitionRepo =
                checkScope.ServiceProvider.GetRequiredService<FinraImportPartitionRepository>();
            if (
                !await FinraListingCoverageCoordinator.HasUnadoptedLegacyPartitions(
                    partitionRepo,
                    Dataset,
                    cancellationToken
                )
            )
                return;
        }

        var tickerMap = await BuildTickerMap(cancellationToken);
        if (tickerMap.Count == 0)
            return;

        var formerSymbols = await _tickerMapService.LoadFormerSymbols(cancellationToken);
        var activeFormerClaims = formerSymbols.ActiveClaims(
            ListingFormerSymbols.Universe(tickerMap)
        );
        await AdoptAndReconcile(
            tickerMap,
            activeFormerClaims,
            floor,
            endDate,
            now.UtcDateTime,
            cancellationToken
        );
    }

    public async Task Import(CancellationToken cancellationToken)
    {
        var recentProcessed = await ReconcileRecentCore(cancellationToken);
        var remaining =
            Math.Max(1, _finraOptions.ShortVolumeBackfillDatesPerCycle) - recentProcessed;
        if (remaining > 0)
            await DrainOwedCore(
                cancellationToken,
                stopBeforeUtc: null,
                maxTotalDates: remaining,
                enforceTimeBudget: false
            );
    }

    /// <summary>
    /// Evening-poll entry point: checks today's exact scope marker and fetches today's file before
    /// building the listing map, treating both 404 and 403 as unpublished for today only.
    /// </summary>
    public async Task ImportToday(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var today = UsMarketCalendar.EasternDate(now);
        if (!UsMarketCalendar.IsTradingDay(today))
            return;

        var floor = ResolveFloor();
        if (floor > today)
            return;

        var isFiltered = FinraImportScope.IsFiltered(_workerOptions.TickersToSync);
        Dictionary<string, EquityListingReference> tickerMap = null;
        string scopeKey;

        if (!isFiltered)
        {
            scopeKey = FinraImportScope.WholeUniverseKey;
            if (await _partitionTracker.IsCompleted(Dataset, scopeKey, today, cancellationToken))
                return;
        }
        else
        {
            tickerMap = await BuildTickerMap(cancellationToken);
            if (tickerMap.Count == 0)
            {
                _logger.LogInformation(
                    "No common stocks resolved for FINRA daily short-volume import; leaving partitions retryable"
                );
                return;
            }
            scopeKey = FinraImportScope.ResolveListingImportScope(
                tickerMap,
                _workerOptions.TickersToSync
            );
            if (await _partitionTracker.IsCompleted(Dataset, scopeKey, today, cancellationToken))
                return;
        }

        List<ShortVolumeRecord> records;
        try
        {
            records = await _finraClient.GetDailyShortVolume(today, cancellationToken);
        }
        catch (HttpRequestException ex)
            when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            _logger.LogDebug(
                "FINRA short-volume files for {Date} are not published yet ({StatusCode}); leaving the partition retryable",
                today,
                ex.StatusCode
            );
            return;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Failed to fetch short volume for {Date}, skipping", today);
            return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }

        if (tickerMap == null)
        {
            tickerMap = await BuildTickerMap(cancellationToken);
            if (tickerMap.Count == 0)
            {
                _logger.LogInformation(
                    "No common stocks resolved for FINRA daily short-volume import; leaving partitions retryable"
                );
                return;
            }
        }

        var (symbolStarts, formerSymbols, universe, holders) = await LoadOverlayContext(
            tickerMap,
            isFiltered,
            cancellationToken
        );
        var activeFormerClaims = formerSymbols.ActiveClaims(universe);
        var eligibleClaimKeys = BuildEligibleClaimKeys(tickerMap, activeFormerClaims);

        if (!isFiltered)
            await AdoptAndReconcile(
                tickerMap,
                activeFormerClaims,
                floor,
                today,
                now.UtcDateTime,
                cancellationToken
            );

        var admitted = symbolStarts.Admitted(tickerMap, today);
        var recovered = ListingFormerSymbols.Recovered(
            formerSymbols.Overlay(admitted, universe, symbolStarts.Admitted(holders, today), today),
            admitted
        );

        var outcome = await PersistWholeMarketDay(
            today,
            records,
            admitted,
            recovered,
            scopeKey,
            now.UtcDateTime,
            alreadyMarked: false,
            isUnfiltered: !isFiltered,
            cancellationToken
        );
        if (outcome == DayImportOutcome.Succeeded && !isFiltered)
            await AdvanceOwedCursorsForWholeMarketDay(
                eligibleClaimKeys,
                today,
                floor,
                now.UtcDateTime,
                cancellationToken
            );
    }

    public Task ReconcileRecent(CancellationToken cancellationToken) =>
        ReconcileRecentCore(cancellationToken);

    public Task DrainOwed(
        CancellationToken cancellationToken,
        DateTimeOffset? stopBeforeUtc = null
    ) =>
        DrainOwedCore(
            cancellationToken,
            stopBeforeUtc,
            maxTotalDates: null,
            enforceTimeBudget: true
        );

    private async Task<int> ReconcileRecentCore(CancellationToken cancellationToken)
    {
        var floor = ResolveFloor();
        var now = _timeProvider.GetUtcNow();
        var endDate = UsMarketCalendar.EasternDate(now);
        if (floor > endDate)
        {
            _logger.LogInformation(
                "Short volume sync floor {Floor} is in the future; nothing to import",
                floor
            );
            return 0;
        }

        var tickerMap = await BuildTickerMap(cancellationToken);
        if (tickerMap.Count == 0)
        {
            _logger.LogInformation(
                "No common stocks resolved for FINRA daily short-volume import; leaving partitions retryable"
            );
            return 0;
        }

        var isFiltered = FinraImportScope.IsFiltered(_workerOptions.TickersToSync);
        var scopeKey = isFiltered
            ? FinraImportScope.ResolveListingImportScope(tickerMap, _workerOptions.TickersToSync)
            : FinraImportScope.WholeUniverseKey;

        var universe = ListingFormerSymbols.Universe(tickerMap);
        var formerSymbols = await _tickerMapService.LoadFormerSymbols(cancellationToken);
        var activeFormerClaims = formerSymbols.ActiveClaims(universe);
        var eligibleClaimKeys = BuildEligibleClaimKeys(tickerMap, activeFormerClaims);

        if (!isFiltered)
            await AdoptAndReconcile(
                tickerMap,
                activeFormerClaims,
                floor,
                endDate,
                now.UtcDateTime,
                cancellationToken
            );

        var recentStart = endDate.AddDays(-CorrectionLookbackDays);
        if (recentStart < floor)
            recentStart = floor;

        var completed = await _partitionTracker.GetCompleted(
            Dataset,
            scopeKey,
            recentStart,
            endDate,
            cancellationToken
        );
        var dates = RecentCandidateDates(recentStart, endDate, now.UtcDateTime, completed).ToList();

        _logger.LogInformation(
            "Reconciling {Attempted} recent FINRA daily short-volume partitions in {Start}..{End}; {Completed} already complete for scope {Scope}",
            dates.Count,
            recentStart,
            endDate,
            completed.Count,
            scopeKey
        );

        if (dates.Count == 0)
            return 0;

        var symbolStarts = await _tickerMapService.LoadSymbolStarts(cancellationToken);
        var holders = isFiltered
            ? (
                await _tickerMapService.BuildUnfilteredNativeListed(
                    cancellationToken,
                    StringComparer.Ordinal
                )
            ).Lines
            : tickerMap;

        foreach (var date in dates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var admitted = symbolStarts.Admitted(tickerMap, date);
            var recovered = ListingFormerSymbols.Recovered(
                formerSymbols.Overlay(
                    admitted,
                    universe,
                    symbolStarts.Admitted(holders, date),
                    date
                ),
                admitted
            );
            var alreadyMarked = completed.ContainsKey(date);
            var outcome = await ImportSingleDay(
                date,
                admitted,
                recovered,
                scopeKey,
                now.UtcDateTime,
                alreadyMarked,
                isUnfiltered: !isFiltered,
                cancellationToken
            );
            if (outcome == DayImportOutcome.Succeeded && !isFiltered)
                await AdvanceOwedCursorsForWholeMarketDay(
                    eligibleClaimKeys,
                    date,
                    floor,
                    now.UtcDateTime,
                    cancellationToken
                );
        }

        return dates.Count;
    }

    private async Task DrainOwedCore(
        CancellationToken cancellationToken,
        DateTimeOffset? stopBeforeUtc,
        int? maxTotalDates,
        bool enforceTimeBudget
    )
    {
        var floor = ResolveFloor();
        var startedAt = _timeProvider.GetUtcNow();
        var endDate = UsMarketCalendar.EasternDate(startedAt);
        if (floor > endDate)
            return;

        DateTimeOffset? deadline = null;
        if (enforceTimeBudget)
        {
            deadline = startedAt + MaxDrainDuration;
            if (stopBeforeUtc is { } explicitStop)
            {
                if (explicitStop < deadline.Value)
                    deadline = explicitStop;
            }
            else if (_finraOptions.EveningPollEnabled)
            {
                var untilWindow = UsMarketCalendar.TimeUntilNextWindowStart(
                    startedAt,
                    TimeSpan.FromHours(_finraOptions.WindowStartHourEt)
                );
                var windowCutoff = startedAt + untilWindow - EveningWindowLeadBuffer;
                if (windowCutoff < deadline.Value)
                    deadline = windowCutoff;
            }

            if (_timeProvider.GetUtcNow() >= deadline.Value)
                return;
        }

        var tickerMap = await BuildTickerMap(cancellationToken);
        if (tickerMap.Count == 0)
            return;

        var isFiltered = FinraImportScope.IsFiltered(_workerOptions.TickersToSync);
        var scopeKey = isFiltered
            ? FinraImportScope.ResolveListingImportScope(tickerMap, _workerOptions.TickersToSync)
            : FinraImportScope.WholeUniverseKey;

        var (symbolStarts, formerSymbols, universe, holders) = await LoadOverlayContext(
            tickerMap,
            isFiltered,
            cancellationToken
        );
        var activeFormerClaims = formerSymbols.ActiveClaims(universe);
        var eligibleClaimKeys = BuildEligibleClaimKeys(tickerMap, activeFormerClaims);

        if (!isFiltered)
            await AdoptAndReconcile(
                tickerMap,
                activeFormerClaims,
                floor,
                endDate,
                startedAt.UtcDateTime,
                cancellationToken
            );

        var batchSize = Math.Max(1, _finraOptions.ShortVolumeBackfillDatesPerCycle);
        var correctionCutoff = endDate.AddDays(-CorrectionLookbackDays);
        var totalProcessed = 0;
        var wholeMarketCompletedThisPass = new HashSet<DateOnly>();
        var attemptedDates = new HashSet<DateOnly>();
        var failedUnmarkedDates = new HashSet<DateOnly>();
        var pinnedKeys = new HashSet<(Guid EquityListingId, string SourceTicker)>();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline is { } limit && _timeProvider.GetUtcNow() >= limit)
                return;

            var budget = maxTotalDates is { } cap
                ? Math.Min(batchSize, cap - totalProcessed)
                : batchSize;
            if (budget <= 0)
                return;

            var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
            var completed = await _partitionTracker.GetCompleted(
                Dataset,
                scopeKey,
                floor,
                endDate,
                cancellationToken
            );

            // Phase 1: Unmarked whole-market dates older than the recent window, newest-first.
            var olderWindowEnd = correctionCutoff.AddDays(-1);
            var unmarkedDates = new List<DateOnly>();
            if (olderWindowEnd >= floor)
            {
                for (var date = olderWindowEnd; date >= floor; date = date.AddDays(-1))
                {
                    if (!UsMarketCalendar.IsTradingDay(date))
                        continue;
                    if (completed.ContainsKey(date) || attemptedDates.Contains(date))
                        continue;
                    unmarkedDates.Add(date);
                    if (unmarkedDates.Count >= budget)
                        break;
                }
            }

            if (unmarkedDates.Count > 0)
            {
                foreach (var date in unmarkedDates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (deadline is { } limitDate && _timeProvider.GetUtcNow() >= limitDate)
                        return;

                    attemptedDates.Add(date);
                    var admitted = symbolStarts.Admitted(tickerMap, date);
                    var recovered = ListingFormerSymbols.Recovered(
                        formerSymbols.Overlay(
                            admitted,
                            universe,
                            symbolStarts.Admitted(holders, date),
                            date
                        ),
                        admitted
                    );
                    var outcome = await ImportSingleDay(
                        date,
                        admitted,
                        recovered,
                        scopeKey,
                        nowUtc,
                        alreadyMarked: false,
                        isUnfiltered: !isFiltered,
                        cancellationToken
                    );
                    totalProcessed++;
                    if (outcome == DayImportOutcome.TransportError)
                        return;
                    if (outcome == DayImportOutcome.Succeeded)
                    {
                        wholeMarketCompletedThisPass.Add(date);
                        if (!isFiltered)
                            await AdvanceOwedCursorsForWholeMarketDay(
                                eligibleClaimKeys,
                                date,
                                floor,
                                nowUtc,
                                cancellationToken
                            );
                    }
                    else
                    {
                        failedUnmarkedDates.Add(date);
                    }
                }

                continue;
            }

            if (isFiltered)
                return;

            // Phase 2: Due per-listing owed dates, newest-first.
            var owedRows = await LoadAndPruneOwedRows(
                eligibleClaimKeys,
                floor,
                endDate,
                nowUtc,
                cancellationToken
            );
            if (owedRows.Count == 0)
                return;

            if (failedUnmarkedDates.Count > 0)
            {
                foreach (
                    var row in owedRows.Where(row =>
                        row.OwedFrom is { } from
                        && row.OwedThrough is { } through
                        && failedUnmarkedDates.Any(d => from <= d && d <= through)
                    )
                )
                    pinnedKeys.Add((row.EquityListingId, row.SourceTicker));
            }

            var unpinnedRows = owedRows
                .Where(row => !pinnedKeys.Contains((row.EquityListingId, row.SourceTicker)))
                .ToList();
            if (unpinnedRows.Count == 0)
                return;

            var recentSessionCutoff = FinraListingCoverageCoordinator.RecentSessionCutoff(
                endDate,
                _finraOptions.OwedRecentSessions
            );
            var deepDue = FinraListingCoverageCoordinator.IsDeepDrainDue(
                owedRows,
                floor,
                recentSessionCutoff,
                nowUtc,
                _finraOptions.OwedHistoryCoalesceDays
            );
            var minEligibleDate = deepDue
                ? floor
                : (recentSessionCutoff > floor ? recentSessionCutoff : floor);

            var dueDates = new List<DateOnly>();
            for (var date = endDate; date >= minEligibleDate; date = date.AddDays(-1))
            {
                if (!UsMarketCalendar.IsTradingDay(date) || attemptedDates.Contains(date))
                    continue;
                if (
                    unpinnedRows.Any(row =>
                        row.OwedFrom is { } from
                        && row.OwedThrough is { } through
                        && from <= date
                        && date <= through
                    )
                )
                {
                    dueDates.Add(date);
                    if (dueDates.Count >= budget)
                        break;
                }
            }

            if (dueDates.Count == 0)
                return;

            foreach (var date in dueDates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (deadline is { } limitDate && _timeProvider.GetUtcNow() >= limitDate)
                    return;

                // If an earlier date in this batch failed and pinned every row covering this date,
                // skip fetching it because none of those cursors can advance past the failed date.
                if (
                    !unpinnedRows.Any(row =>
                        !pinnedKeys.Contains((row.EquityListingId, row.SourceTicker))
                        && row.OwedFrom is { } from
                        && row.OwedThrough is { } through
                        && from <= date
                        && date <= through
                    )
                )
                    continue;

                var activeUnpinnedKeys =
                    pinnedKeys.Count == 0
                        ? eligibleClaimKeys
                        : eligibleClaimKeys.Where(key => !pinnedKeys.Contains(key)).ToHashSet();

                attemptedDates.Add(date);

                if (wholeMarketCompletedThisPass.Contains(date))
                {
                    await AdvanceOwedCursorsForWholeMarketDay(
                        activeUnpinnedKeys,
                        date,
                        floor,
                        nowUtc,
                        cancellationToken
                    );
                    continue;
                }

                var admitted = symbolStarts.Admitted(tickerMap, date);
                var recovered = ListingFormerSymbols.Recovered(
                    formerSymbols.Overlay(
                        admitted,
                        universe,
                        symbolStarts.Admitted(holders, date),
                        date
                    ),
                    admitted
                );
                var isMarked = completed.ContainsKey(date);
                DayImportOutcome outcome;
                if (!isMarked || date >= correctionCutoff)
                {
                    outcome = await ImportSingleDay(
                        date,
                        admitted,
                        recovered,
                        scopeKey,
                        nowUtc,
                        alreadyMarked: isMarked,
                        isUnfiltered: true,
                        cancellationToken
                    );
                    totalProcessed++;
                    if (outcome == DayImportOutcome.TransportError)
                        return;
                    if (outcome == DayImportOutcome.Succeeded)
                    {
                        wholeMarketCompletedThisPass.Add(date);
                        await AdvanceOwedCursorsForWholeMarketDay(
                            activeUnpinnedKeys,
                            date,
                            floor,
                            nowUtc,
                            cancellationToken
                        );
                    }
                    else
                    {
                        PinRowsCoveringOrAbove(unpinnedRows, date, pinnedKeys);
                    }
                }
                else
                {
                    outcome = await ImportSingleDayDelta(
                        date,
                        admitted,
                        recovered,
                        activeUnpinnedKeys,
                        floor,
                        nowUtc,
                        cancellationToken
                    );
                    totalProcessed++;
                    if (outcome == DayImportOutcome.TransportError)
                        return;
                    if (outcome != DayImportOutcome.Succeeded)
                        PinRowsCoveringOrAbove(unpinnedRows, date, pinnedKeys);
                }
            }
        }
    }

    private static void PinRowsCoveringOrAbove(
        List<FinraListingCoverage> rows,
        DateOnly failedDate,
        HashSet<(Guid EquityListingId, string SourceTicker)> pinnedKeys
    )
    {
        foreach (
            var row in rows.Where(row => row.OwedThrough is { } through && through >= failedDate)
        )
            pinnedKeys.Add((row.EquityListingId, row.SourceTicker));
    }

    private static HashSet<(Guid EquityListingId, string SourceTicker)> BuildEligibleClaimKeys(
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> activeFormerClaims
    )
    {
        var keys = new HashSet<(Guid, string)>(tickerMap.Count + activeFormerClaims.Count);
        foreach (var (ticker, listing) in tickerMap)
            keys.Add((listing.EquityListingId, ticker));
        foreach (var claim in activeFormerClaims)
            keys.Add(claim);
        return keys;
    }

    private DateOnly ResolveFloor() => ResolveFloor(_workerOptions);

    /// <summary>The first date to import: the configured one, or FINRA's first consolidated file.</summary>
    internal static DateOnly ResolveFloor(WorkerOptions workerOptions)
    {
        var floor = SyncDateResolver.Resolve(default, workerOptions);
        return floor < FirstConsolidatedFileDate ? FirstConsolidatedFileDate : floor;
    }

    private async Task<Dictionary<string, EquityListingReference>> BuildTickerMap(
        CancellationToken cancellationToken
    )
    {
        var tickerMap = await _tickerMapService.BuildNativeListed(
            _workerOptions.TickersToSync,
            cancellationToken,
            StringComparer.Ordinal
        );
        // The daily files spell every line exactly, so secondary lines need no symbol bridge.
        foreach (
            var (ticker, listing) in await _tickerMapService.BuildSecondaryNativeListed(
                tickerMap.Keys,
                _workerOptions.TickersToSync,
                cancellationToken,
                StringComparer.Ordinal
            )
        )
            tickerMap.TryAdd(ticker, listing);
        return tickerMap;
    }

    private async Task<(
        ListingSymbolStarts SymbolStarts,
        ListingFormerSymbols FormerSymbols,
        Dictionary<Guid, EquityListingReference> Universe,
        Dictionary<string, EquityListingReference> Holders
    )> LoadOverlayContext(
        Dictionary<string, EquityListingReference> tickerMap,
        bool isFiltered,
        CancellationToken cancellationToken
    )
    {
        // The map holds today's symbols, but a recycled symbol named another security before its
        // listing's recorded start; those dates skip it so the earlier holder's volume is never
        // filed under the listing that holds the symbol now.
        var symbolStarts = await _tickerMapService.LoadSymbolStarts(cancellationToken);
        // A renamed listing's former symbol names it within its recorded span.
        var formerSymbols = await _tickerMapService.LoadFormerSymbols(cancellationToken);
        var universe = ListingFormerSymbols.Universe(tickerMap);
        // A former symbol yields to every current line that holds it, so a filtered import still
        // leaves it to a holder outside the filter.
        var holders = isFiltered
            ? (
                await _tickerMapService.BuildUnfilteredNativeListed(
                    cancellationToken,
                    StringComparer.Ordinal
                )
            ).Lines
            : tickerMap;
        return (symbolStarts, formerSymbols, universe, holders);
    }

    private async Task AdoptAndReconcile(
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> activeFormerClaims,
        DateOnly floor,
        DateOnly endDate,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var coverageRepo =
            scope.ServiceProvider.GetRequiredService<FinraListingCoverageRepository>();
        var partitionRepo =
            scope.ServiceProvider.GetRequiredService<FinraImportPartitionRepository>();
        var volumeRepo = scope.ServiceProvider.GetRequiredService<DailyShortVolumeRepository>();
        await FinraListingCoverageCoordinator.AdoptAndReconcile(
            coverageRepo,
            partitionRepo,
            Dataset,
            tickerMap,
            activeFormerClaims,
            async ct =>
                (
                    await volumeRepo
                        .GetAll()
                        .Select(row => row.EquityListingId)
                        .Distinct()
                        .ToListAsync(ct)
                ).ToHashSet(),
            floor,
            endDate,
            now,
            isWeekly: false,
            cancellationToken
        );
    }

    private async Task<List<FinraListingCoverage>> LoadAndPruneOwedRows(
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> eligibleClaimKeys,
        DateOnly floor,
        DateOnly endDate,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var coverageRepo =
            scope.ServiceProvider.GetRequiredService<FinraListingCoverageRepository>();
        var rows = await coverageRepo.GetOwed(Dataset).ToListAsync(cancellationToken);
        var pruned = false;
        var remaining = new List<FinraListingCoverage>(rows.Count);
        foreach (
            var row in rows.Where(row =>
                eligibleClaimKeys.Contains((row.EquityListingId, row.SourceTicker))
            )
        )
        {
            if (FinraListingCoverageCoordinator.PruneEmptyDailyRange(row, floor, endDate, now))
                pruned = true;
            else
                remaining.Add(row);
        }

        if (pruned)
            await coverageRepo.SaveChanges();
        return remaining;
    }

    private async Task AdvanceOwedCursorsForWholeMarketDay(
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> eligibleClaimKeys,
        DateOnly date,
        DateOnly floor,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var coverageRepo =
            scope.ServiceProvider.GetRequiredService<FinraListingCoverageRepository>();
        var owedRows = await coverageRepo
            .GetOwed(Dataset)
            .Where(row => row.OwedFrom <= date && row.OwedThrough >= date)
            .ToListAsync(cancellationToken);
        var changed = false;
        foreach (
            var row in owedRows.Where(row =>
                eligibleClaimKeys.Contains((row.EquityListingId, row.SourceTicker))
            )
        )
        {
            if (FinraListingCoverageCoordinator.AdvanceDailyCursor(row, date, floor, now))
                changed = true;
        }
        if (changed)
            await coverageRepo.SaveChanges();
    }

    private static IEnumerable<DateOnly> RecentCandidateDates(
        DateOnly recentStart,
        DateOnly endDate,
        DateTime now,
        IReadOnlyDictionary<DateOnly, FinraImportPartition> completed
    )
    {
        var refreshBefore = now - RecentPartitionRefreshInterval;

        for (var date = endDate; date >= recentStart; date = date.AddDays(-1))
        {
            if (!UsMarketCalendar.IsTradingDay(date))
                continue;

            if (!completed.TryGetValue(date, out var partition))
            {
                yield return date;
                continue;
            }

            if (partition.ImportedAt <= refreshBefore)
                yield return date;
        }
    }

    /// <param name="formerSymbols">The former symbols that name a listing of the map that day.</param>
    private async Task<DayImportOutcome> ImportSingleDay(
        DateOnly date,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlyDictionary<string, EquityListingReference> formerSymbols,
        string scopeKey,
        DateTime importedAt,
        bool alreadyMarked,
        bool isUnfiltered,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var records = await _finraClient.GetDailyShortVolume(date, cancellationToken);
            return await PersistWholeMarketDay(
                date,
                records,
                tickerMap,
                formerSymbols,
                scopeKey,
                importedAt,
                alreadyMarked,
                isUnfiltered,
                cancellationToken
            );
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.LogDebug(
                "FINRA short-volume files for {Date} are not published yet; leaving the partition retryable",
                date
            );
            return DayImportOutcome.TransportError;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Failed to fetch short volume for {Date}, skipping", date);
            return DayImportOutcome.TransportError;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Error importing short volume for {Date}", date);
            await _errorReporter.Report(
                ErrorSource.FinraScraper,
                "ShortVolume.ImportDate",
                ex,
                $"date: {date}"
            );
            return DayImportOutcome.Failed;
        }
    }

    private async Task<DayImportOutcome> PersistWholeMarketDay(
        DateOnly date,
        List<ShortVolumeRecord> records,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlyDictionary<string, EquityListingReference> formerSymbols,
        string scopeKey,
        DateTime importedAt,
        bool alreadyMarked,
        bool isUnfiltered,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var aggregated = AggregateVolumesByStock(records, tickerMap, date);
            // A former symbol sees only the records no current symbol resolved, and files only
            // where its listing's current symbol traded nothing that day; it never joins a
            // current-symbol sum. It never repairs a case-fold collision either, so no stored
            // current-symbol row is deleted because of it.
            var recovered = AggregateVolumesByStock(
                records.Where(record =>
                    !string.IsNullOrEmpty(record.Symbol) && !tickerMap.ContainsKey(record.Symbol)
                ),
                formerSymbols,
                date
            )
                .Values.Where(volume => !aggregated.ContainsKey(volume.EquityListingId))
                .ToList();
            var collisionOnlyStocks = CollisionOnlyStocks(records, tickerMap, aggregated);
            var (totalImported, newConflicts) = await UpsertDay(
                aggregated.Values,
                recovered,
                collisionOnlyStocks,
                date,
                isolateConflicts: alreadyMarked && isUnfiltered,
                importedAt,
                cancellationToken
            );
            await _partitionTracker.MarkImported(
                Dataset,
                scopeKey,
                date,
                importedAt,
                cancellationToken
            );
            await ReportAttributionConflicts(date, newConflicts);

            _logger.LogInformation(
                "Imported {Count} short volume records for {Date}",
                totalImported,
                date
            );
            return DayImportOutcome.Succeeded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Error importing short volume for {Date}", date);
            await _errorReporter.Report(
                ErrorSource.FinraScraper,
                "ShortVolume.ImportDate",
                ex,
                $"date: {date}"
            );
            return DayImportOutcome.Failed;
        }
    }

    private async Task<DayImportOutcome> ImportSingleDayDelta(
        DateOnly date,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlyDictionary<string, EquityListingReference> formerSymbols,
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> eligibleClaimKeys,
        DateOnly floor,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var records = await _finraClient.GetDailyShortVolume(date, cancellationToken);
            // Resolve symbols across the full universe first so class-share precedence,
            // current-holder priority, and former-symbol exclusion match a full-market pass.
            var aggregated = AggregateVolumesByStock(records, tickerMap, date);
            var recovered = AggregateVolumesByStock(
                records.Where(record =>
                    !string.IsNullOrEmpty(record.Symbol) && !tickerMap.ContainsKey(record.Symbol)
                ),
                formerSymbols,
                date
            )
                .Values.Where(volume => !aggregated.ContainsKey(volume.EquityListingId))
                .ToList();
            var collisionOnlyStocks = CollisionOnlyStocks(records, tickerMap, aggregated);

            var (totalImported, newConflicts) = await UpsertDayDelta(
                aggregated.Values,
                recovered,
                collisionOnlyStocks,
                eligibleClaimKeys,
                date,
                floor,
                now,
                cancellationToken
            );
            await ReportAttributionConflicts(date, newConflicts);

            _logger.LogInformation(
                "Backfilled {Count} owed short volume records for {Date}",
                totalImported,
                date
            );
            return DayImportOutcome.Succeeded;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to fetch short volume for owed backfill date {Date}; stopping drain",
                date
            );
            return DayImportOutcome.TransportError;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error backfilling owed short volume for {Date}", date);
            await _errorReporter.Report(
                ErrorSource.FinraScraper,
                "ShortVolume.BackfillOwedDate",
                ex,
                $"date: {date}"
            );
            return DayImportOutcome.Failed;
        }
    }

    private async Task<(int Imported, List<AttributionConflict> NewConflicts)> UpsertDay(
        IEnumerable<DailyShortVolume> volumes,
        IEnumerable<DailyShortVolume> recovered,
        IReadOnlyDictionary<Guid, string> collisionOnlyListings,
        DateOnly date,
        bool isolateConflicts,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var listingRepo = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var repo = scope.ServiceProvider.GetRequiredService<DailyShortVolumeRepository>();

        var batch = volumes.ToList();
        var recoveredBatch = recovered.ToList();
        var listingIds = batch
            .Concat(recoveredBatch)
            .Select(row => row.EquityListingId)
            .Distinct()
            .ToList();
        var retainedIds = (
            await listingRepo
                .GetAll()
                .Where(row => listingIds.Contains(row.Id))
                .Select(row => row.Id)
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var validBatch = batch.Where(row => retainedIds.Contains(row.EquityListingId)).ToList();
        var validRecovered = recoveredBatch
            .Where(row => retainedIds.Contains(row.EquityListingId))
            .ToList();
        LogDroppedRows(
            batch.Count + recoveredBatch.Count - validBatch.Count - validRecovered.Count,
            date
        );

        var existing = await repo.GetByDate(date)
            .ToDictionaryAsync(volume => volume.EquityListingId, cancellationToken);
        var newConflicts = new List<AttributionConflict>();
        var writableBatch = new List<DailyShortVolume>(validBatch.Count);
        var conflictedVolumes = new List<(DailyShortVolume Volume, string StoredTicker)>();

        foreach (var volume in validBatch)
        {
            if (
                existing.TryGetValue(volume.EquityListingId, out var stored)
                && !string.Equals(
                    stored.ListedTicker,
                    volume.ListedTicker,
                    StringComparison.Ordinal
                )
            )
            {
                if (!isolateConflicts)
                    throw new InvalidOperationException(
                        $"FINRA source attribution disagrees for listing {volume.EquityListingId}; original observations were retained."
                    );
                conflictedVolumes.Add((volume, stored.ListedTicker));
                continue;
            }
            writableBatch.Add(volume);
        }

        if (conflictedVolumes.Count > 0)
        {
            var coverageRepo =
                scope.ServiceProvider.GetRequiredService<FinraListingCoverageRepository>();
            var conflictIds = conflictedVolumes
                .Select(entry => entry.Volume.EquityListingId)
                .Distinct()
                .ToList();
            var coverageRows = await coverageRepo
                .GetByDataset(Dataset)
                .Where(row => conflictIds.Contains(row.EquityListingId))
                .ToListAsync(cancellationToken);
            RecordConflictsOnCoverage(coverageRows, conflictedVolumes, date, now, newConflicts);
        }

        // A former symbol's record never replaces a row stored under another symbol: the stored
        // row stands and the date still completes.
        var filedRecovered = validRecovered
            .Where(volume =>
                !existing.TryGetValue(volume.EquityListingId, out var stored)
                || string.Equals(stored.ListedTicker, volume.ListedTicker, StringComparison.Ordinal)
            )
            .ToList();
        foreach (var volume in writableBatch.Concat(filedRecovered))
            UpsertVolume(repo, existing, volume);

        var stale = existing
            .Values.Where(volume =>
                collisionOnlyListings.TryGetValue(volume.EquityListingId, out var sourceTicker)
                && string.Equals(volume.ListedTicker, sourceTicker, StringComparison.Ordinal)
            )
            .ToList();
        if (stale.Count > 0)
        {
            repo.Delete(stale);
            _logger.LogInformation(
                "Deleted {Count} case-fold-only short volume rows for {Date}",
                stale.Count,
                date
            );
        }

        await repo.SaveChanges();
        return (writableBatch.Count + filedRecovered.Count, newConflicts);
    }

    private async Task<(int Imported, List<AttributionConflict> NewConflicts)> UpsertDayDelta(
        IEnumerable<DailyShortVolume> volumes,
        IEnumerable<DailyShortVolume> recovered,
        IReadOnlyDictionary<Guid, string> collisionOnlyListings,
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> eligibleClaimKeys,
        DateOnly date,
        DateOnly floor,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var listingRepo = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var repo = scope.ServiceProvider.GetRequiredService<DailyShortVolumeRepository>();
        var coverageRepo =
            scope.ServiceProvider.GetRequiredService<FinraListingCoverageRepository>();

        var owedRows = (
            await coverageRepo
                .GetOwed(Dataset)
                .Where(row => row.OwedFrom <= date && row.OwedThrough >= date)
                .ToListAsync(cancellationToken)
        )
            .Where(row => eligibleClaimKeys.Contains((row.EquityListingId, row.SourceTicker)))
            .ToList();
        if (owedRows.Count == 0)
            return (0, []);

        var owedListingIds = owedRows.Select(row => row.EquityListingId).ToHashSet();
        var batch = volumes.Where(row => owedListingIds.Contains(row.EquityListingId)).ToList();
        var recoveredBatch = recovered
            .Where(row => owedListingIds.Contains(row.EquityListingId))
            .ToList();
        var listingIds = batch
            .Concat(recoveredBatch)
            .Select(row => row.EquityListingId)
            .Distinct()
            .ToList();
        var retainedIds =
            listingIds.Count == 0
                ? new HashSet<Guid>()
                : (
                    await listingRepo
                        .GetAll()
                        .Where(row => listingIds.Contains(row.Id))
                        .Select(row => row.Id)
                        .ToListAsync(cancellationToken)
                ).ToHashSet();
        var validBatch = batch.Where(row => retainedIds.Contains(row.EquityListingId)).ToList();
        var validRecovered = recoveredBatch
            .Where(row => retainedIds.Contains(row.EquityListingId))
            .ToList();
        LogDroppedRows(
            batch.Count + recoveredBatch.Count - validBatch.Count - validRecovered.Count,
            date
        );

        var existing = await repo.GetByDate(date)
            .Where(volume => owedListingIds.Contains(volume.EquityListingId))
            .ToDictionaryAsync(volume => volume.EquityListingId, cancellationToken);

        var newConflicts = new List<AttributionConflict>();
        var writableBatch = new List<DailyShortVolume>(validBatch.Count);
        var conflictedVolumes = new List<(DailyShortVolume Volume, string StoredTicker)>();
        foreach (var volume in validBatch)
        {
            if (
                existing.TryGetValue(volume.EquityListingId, out var stored)
                && !string.Equals(
                    stored.ListedTicker,
                    volume.ListedTicker,
                    StringComparison.Ordinal
                )
            )
            {
                conflictedVolumes.Add((volume, stored.ListedTicker));
                continue;
            }
            writableBatch.Add(volume);
        }

        if (conflictedVolumes.Count > 0)
            RecordConflictsOnCoverage(owedRows, conflictedVolumes, date, now, newConflicts);

        var filedRecovered = validRecovered
            .Where(volume =>
                !existing.TryGetValue(volume.EquityListingId, out var stored)
                || string.Equals(stored.ListedTicker, volume.ListedTicker, StringComparison.Ordinal)
            )
            .ToList();
        foreach (var volume in writableBatch.Concat(filedRecovered))
            UpsertVolume(repo, existing, volume);

        var stale = existing
            .Values.Where(volume =>
                owedListingIds.Contains(volume.EquityListingId)
                && collisionOnlyListings.TryGetValue(volume.EquityListingId, out var sourceTicker)
                && string.Equals(volume.ListedTicker, sourceTicker, StringComparison.Ordinal)
            )
            .ToList();
        if (stale.Count > 0)
        {
            repo.Delete(stale);
            _logger.LogInformation(
                "Deleted {Count} case-fold-only short volume rows for {Date}",
                stale.Count,
                date
            );
        }

        foreach (var row in owedRows)
            FinraListingCoverageCoordinator.AdvanceDailyCursor(row, date, floor, now);

        // Upserts and cursor advances share the same scoped DbContext and commit atomically.
        await repo.SaveChanges();
        return (writableBatch.Count + filedRecovered.Count, newConflicts);
    }

    private static void RecordConflictsOnCoverage(
        List<FinraListingCoverage> coverageRows,
        List<(DailyShortVolume Volume, string StoredTicker)> conflicts,
        DateOnly date,
        DateTime now,
        List<AttributionConflict> newConflicts
    )
    {
        foreach (var (volume, storedTicker) in conflicts)
        {
            var matching = coverageRows
                .Where(row =>
                    row.EquityListingId == volume.EquityListingId
                    && string.Equals(
                        row.SourceTicker,
                        volume.ListedTicker,
                        StringComparison.Ordinal
                    )
                )
                .ToList();
            if (matching.Count == 0)
                matching = coverageRows
                    .Where(row => row.EquityListingId == volume.EquityListingId)
                    .ToList();

            var alreadyRecorded =
                matching.Count > 0 && matching.All(row => row.LastConflictDate == date);
            foreach (var row in matching)
            {
                row.LastConflictDate = date;
                row.UpdatedAt = now;
            }

            if (!alreadyRecorded)
                newConflicts.Add(
                    new AttributionConflict(
                        volume.EquityListingId,
                        storedTicker,
                        volume.ListedTicker
                    )
                );
        }
    }

    private async Task ReportAttributionConflicts(
        DateOnly date,
        List<AttributionConflict> conflicts
    )
    {
        foreach (var conflict in conflicts)
        {
            var message =
                $"FINRA source attribution disagrees for listing {conflict.EquityListingId} on {date}: stored {conflict.StoredTicker}, incoming {conflict.IncomingTicker}; original observations were retained.";
            _logger.LogWarning(
                "FINRA source attribution disagrees for listing {ListingId} on {Date}: stored {StoredTicker}, incoming {IncomingTicker}; original observations were retained",
                conflict.EquityListingId,
                date,
                conflict.StoredTicker,
                conflict.IncomingTicker
            );
            await _errorReporter.Report(
                ErrorSource.FinraScraper,
                "ShortVolume.AttributionConflict",
                message,
                stackTrace: null,
                requestSummary: $"date: {date}, listing: {conflict.EquityListingId}"
            );
        }
    }

    // Only repair observations attributed to the same source ticker as the current claim.
    // Stable listing IDs survive renames; an old ticker's legitimate history must survive too.
    private static Dictionary<Guid, string> CollisionOnlyStocks(
        List<ShortVolumeRecord> records,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlyDictionary<Guid, DailyShortVolume> aggregated
    )
    {
        var fileSymbolsOrdinal = new HashSet<string>(StringComparer.Ordinal);
        var fileSymbolsCaseInsensitive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            if (string.IsNullOrEmpty(record.Symbol))
                continue;
            fileSymbolsOrdinal.Add(record.Symbol);
            fileSymbolsCaseInsensitive.Add(record.Symbol);
        }

        var collisionOnly = new Dictionary<Guid, string>();
        foreach (var (ticker, listing) in tickerMap)
        {
            if (aggregated.ContainsKey(listing.EquityListingId))
                continue;
            // Deletion is unrecoverable, so it is confined to the population the case-fold
            // could actually corrupt: all-uppercase tickers (every stored ticker today). A
            // mixed-case ticker would permanently miss the ordinal map, and flagging it here
            // would delete its rows every day the file mentions its symbol.
            if (ticker.Any(char.IsLower))
                continue;
            // The ordinal-absence clause is redundant TODAY (a symbol equal to the ticker
            // would have aggregated, so the ContainsKey guard already skipped this stock) but
            // deliberately kept load-bearing: the moment AggregateVolumesByStock learns to
            // filter records (e.g. dropping zero-volume rows), a filtered-but-present exact
            // symbol must still protect the stock from deletion.
            if (fileSymbolsCaseInsensitive.Contains(ticker) && !fileSymbolsOrdinal.Contains(ticker))
                collisionOnly[listing.EquityListingId] = listing.ListedTicker;
        }

        return collisionOnly;
    }

    private void LogDroppedRows(int dropped, DateOnly date)
    {
        if (dropped == 0)
            return;

        _logger.LogWarning(
            "Dropped {Dropped} short volume rows for {Date} referencing listing IDs no longer in the database",
            dropped,
            date
        );
    }

    private static void UpsertVolume(
        DailyShortVolumeRepository repository,
        IReadOnlyDictionary<Guid, DailyShortVolume> existing,
        DailyShortVolume volume
    )
    {
        var key = volume.EquityListingId;
        if (!existing.TryGetValue(key, out var current))
        {
            repository.Add(volume);
            return;
        }

        current.ShortVolume = volume.ShortVolume;
        current.ShortExemptVolume = volume.ShortExemptVolume;
        current.TotalVolume = volume.TotalVolume;
        current.Market = volume.Market;
    }

    internal static Dictionary<Guid, DailyShortVolume> AggregateVolumesByStock(
        IEnumerable<ShortVolumeRecord> records,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        DateOnly currentDate
    )
    {
        var aggregated = new Dictionary<Guid, DailyShortVolume>();
        foreach (var record in records)
        {
            if (
                string.IsNullOrEmpty(record.Symbol)
                || !tickerMap.TryGetValue(record.Symbol, out var listing)
            )
            {
                continue;
            }

            if (!aggregated.TryGetValue(listing.EquityListingId, out var volume))
            {
                volume = new DailyShortVolume
                {
                    EquityListingId = listing.EquityListingId,
                    ListedTicker = listing.ListedTicker,
                    Date = currentDate,
                };
                aggregated[listing.EquityListingId] = volume;
            }

            volume.ShortVolume += record.ShortVolume ?? 0;
            volume.ShortExemptVolume += record.ShortExemptVolume ?? 0;
            volume.TotalVolume += record.TotalVolume ?? 0;
            volume.Market = MergeMarketCodes(volume.Market, record.MarketCode);
        }

        return aggregated;
    }

    private static string MergeMarketCodes(string current, string additional)
    {
        var markets = new[] { current, additional }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries))
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal);
        var merged = string.Join(',', markets);
        return merged.Length == 0 ? null : merged;
    }
}
