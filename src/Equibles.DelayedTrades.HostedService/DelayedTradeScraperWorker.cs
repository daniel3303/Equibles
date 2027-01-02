using Equibles.DelayedTrades.BusinessLogic;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.BusinessLogic.RetiredLines;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.BusinessLogic.SessionResults;
using Equibles.DelayedTrades.BusinessLogic.SkippedSessions;
using Equibles.DelayedTrades.Data.Models;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.DelayedTrades;
using Microsoft.EntityFrameworkCore;

namespace Equibles.DelayedTrades.HostedService;

// A quiet control loop: every catalog market with a delayed-trades source is polled inside its own session,
// settled after midnight local and re-checked once a day (a venue publishing parts is polled more often from
// earlier and never re-checked); every outcome lands on the market's registration row. A market whose catalog entry
// names a session-results source has its settled sessions compared with the venue's own results on a slower cadence,
// and once a local day its closed dates of any age swept of the feed's placeholder bars (SessionResultsRepairService).
// A market whose catalog entry names a retired-line source has the lines its register records as terminated stored as
// withdrawn listings with their history, a few an hour (RetiredLineService): the same venue archive, pace and ledgers.
public class DelayedTradeScraperWorker(
    IServiceScopeFactory scopeFactory,
    IOptions<DelayedTradeScraperOptions> options,
    ErrorReporter errorReporter,
    ILogger<DelayedTradeScraperWorker> logger
) : BackgroundService
{
    private readonly Dictionary<string, DelayedTradeMarketState> _states = new(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, DateTime> _sessionResultsRunAt = new(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, DateTime> _retiredLinesRunAt = new(StringComparer.Ordinal);
    private DateOnly? _prunedOn;
    private DateOnly? _seededOn;

    // Final refreshes that bring nothing newer than the whole closing file already kept before the day is left at it.
    private const int MaxFruitlessRefreshes = 3;

    private string CacheRoot =>
        options.Value.PartCacheDirectory ?? DelayedTradeSessionFileStore.DefaultRoot;
    private DelayedTradeSessionFileStore SessionStore => new(CacheRoot);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunDueMarkets(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Delayed trades control loop faulted");
                await errorReporter.Report(
                    ErrorSource.DelayedTradeScraper,
                    "DelayedTradeScraperWorker.RunDueMarkets",
                    exception
                );
            }
            try
            {
                await Task.Delay(
                    TimeSpan.FromMinutes(Math.Max(1, options.Value.ControlIntervalMinutes)),
                    stoppingToken
                );
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task RunDueMarkets(CancellationToken stoppingToken)
    {
        var utcNow = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(utcNow);
        if (_seededOn != today)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<EquityMarketRegistrationRepository>()
                .EnsureSeeded(EquityMarketCatalog.All, stoppingToken);
            _seededOn = today;
        }
        Dictionary<string, bool> readsParts;
        await using (var scope = scopeFactory.CreateAsyncScope())
            readsParts = scope
                .ServiceProvider.GetServices<IDelayedTradeSource>()
                .ToDictionary(
                    source => source.SourceKey,
                    source => source is IIncrementalDelayedTradeSource,
                    StringComparer.Ordinal
                );
        foreach (var market in EquityMarketCatalog.All)
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (market.DelayedTradeSource == null || market.DelayedTradeLocationCode == null)
                continue;
            var isParts = readsParts.GetValueOrDefault(market.DelayedTradeSource);
            var state = State(market.Code);
            if (!isParts && !state.IsSeeded)
                await SeedMarketState(market, state, utcNow, stoppingToken);
            var plan = DelayedTradeSchedule.Plan(
                market,
                DelayedTradeClock.Zone(market),
                utcNow,
                options.Value,
                state,
                isParts
            );
            if (plan.IsEmpty)
                continue;
            await RunMarket(market, plan, state, utcNow, stoppingToken);
        }
        var repairInterval = TimeSpan.FromMinutes(
            Math.Max(1, options.Value.SessionResultsPassMinutes)
        );
        foreach (var market in EquityMarketCatalog.All)
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (market.SessionResultsSource == null)
                continue;
            if (
                _sessionResultsRunAt.TryGetValue(market.Code, out var ranAt)
                && utcNow - ranAt < repairInterval
            )
                continue;
            _sessionResultsRunAt[market.Code] = utcNow;
            await RunSessionResultsRepair(market, utcNow, stoppingToken);
        }
        var retiredInterval = TimeSpan.FromMinutes(
            Math.Max(1, options.Value.RetiredLinesPassMinutes)
        );
        foreach (
            var market in EquityMarketCatalog.All.Where(market => market.RetiredLineSource != null)
        )
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (
                _retiredLinesRunAt.TryGetValue(market.Code, out var ranAt)
                && utcNow - ranAt < retiredInterval
            )
                continue;
            _retiredLinesRunAt[market.Code] = utcNow;
            await RunRetiredLines(market, utcNow, stoppingToken);
        }
        if (_prunedOn != today)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope
                .ServiceProvider.GetRequiredService<DelayedTradeImportService>()
                .PruneCaptures(utcNow, stoppingToken);
            _prunedOn = today;
        }
    }

    // Seeds owed sessions, fallback-sourced coverage and today's closing-poll state once per process so the
    // 1-minute schedule tick never queries the database or disk.
    internal async Task SeedMarketState(
        EquityMarket market,
        DelayedTradeMarketState state,
        DateTime utcNow,
        CancellationToken stoppingToken
    )
    {
        var zone = DelayedTradeClock.Zone(market);
        var localToday = DelayedTradeClock.LocalDate(utcNow, zone);
        var retentionDays = Math.Max(1, options.Value.ClosingSessionRetentionDays);
        var fromDate = localToday.AddDays(-retentionDays);

        await using var scope = scopeFactory.CreateAsyncScope();
        var captures =
            scope.ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>();
        var partitions =
            scope.ServiceProvider.GetRequiredService<DelayedTradeImportPartitionRepository>();

        var seen = await captures.GetSessionsSeenIntraday(
            market.Code,
            fromDate,
            localToday,
            stoppingToken
        );
        var currentUrls = await captures.GetCurrentSessionUrls(
            market.Code,
            fromDate,
            stoppingToken
        );
        var marked = await partitions
            .GetByScope(DelayedTradeDataset.SettledBars, market.Code)
            .Where(row => row.PartitionDate >= fromDate)
            .Select(row => row.PartitionDate)
            .ToListAsync(stoppingToken);
        var markedSet = marked.ToHashSet();
        var latest = await partitions.GetLatestMarker(
            DelayedTradeDataset.SettledBars,
            market.Code,
            stoppingToken
        );

        state.OwedSessions.Clear();
        state.KeptOwedSessions.Clear();
        var store = SessionStore;
        foreach (var day in seen)
        {
            if (markedSet.Contains(day))
                continue;
            state.OwedSessions.Add(day);
            if (ReadSafe(store, market.Code, day) != null)
                state.KeptOwedSessions.Add(day);
        }
        AddSessionsOnDisk(store, market, state, fromDate, localToday, markedSet);
        if (
            ReadSafe(store, market.Code, localToday) is { IsWhole: true } today
            && DelayedTradeClock.Local(today.File.FetchedAtUtc, zone)
                >= localToday.ToDateTime(
                    DelayedTradeSchedule.FinalRefreshTime(market, options.Value)
                )
        )
            state.ClosingPollResolvedDate = localToday;
        state.DeliveriesPending = HasDeliveriesSafe(market.Code);
        state.NewestMarkerFallbackDate = IsFallbackMarker(latest, currentUrls)
            ? latest.PartitionDate
            : null;
        state.IsSeeded = true;
    }

    // Adds the unmarked sessions known from their kept closing file alone: the poll that kept one may have failed to save
    // its readings and its ledger row, and nothing else would say the session traded.
    private void AddSessionsOnDisk(
        DelayedTradeSessionFileStore store,
        EquityMarket market,
        DelayedTradeMarketState state,
        DateOnly fromDate,
        DateOnly throughDate,
        IReadOnlySet<DateOnly> marked
    )
    {
        bool IsNewKeptSession(DateOnly day) =>
            day >= fromDate
            && day <= throughDate
            && !marked.Contains(day)
            && !state.OwedSessions.Contains(day)
            && ReadSafe(store, market.Code, day) != null;

        foreach (var day in DaysSafe(store, market.Code).Where(IsNewKeptSession))
        {
            state.OwedSessions.Add(day);
            state.KeptOwedSessions.Add(day);
        }
    }

    internal async Task RunMarket(
        EquityMarket market,
        DelayedTradePlan plan,
        DelayedTradeMarketState state,
        DateTime utcNow,
        CancellationToken stoppingToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var source = scope
            .ServiceProvider.GetServices<IDelayedTradeSource>()
            .FirstOrDefault(candidate => candidate.SourceKey == market.DelayedTradeSource);
        if (source == null)
        {
            logger.LogWarning(
                "{Market} names delayed-trade source {Source}, which is not registered",
                market.Code,
                market.DelayedTradeSource
            );
            return;
        }
        var isParts = source is IIncrementalDelayedTradeSource;
        var zone = DelayedTradeClock.Zone(market);
        var localNow = DelayedTradeClock.Local(utcNow, zone);
        var localDate = DateOnly.FromDateTime(localNow);
        var importer = scope.ServiceProvider.GetRequiredService<DelayedTradeImportService>();
        string error = null;
        DateTime? capturedAt = null;
        DateOnly? settledDate = null;
        // The sessions a sink failed to take in this pass: their kept files wait for the next one.
        var undelivered = new HashSet<DateOnly>();

        if (plan.Settle || plan.Recheck)
        {
            state.LastSettleAttemptUtc = utcNow;
            DelayedTradeSettleResult settleResult = null;
            try
            {
                settleResult = await importer.SettleSession(
                    market,
                    source,
                    plan.Rederive,
                    utcNow,
                    stoppingToken
                );
                if (plan.Recheck)
                    state.LastRecheckDate = localDate;
                if (plan.LateAuthoritativeCheck)
                    state.LastLateAuthoritativeCheckDate = localDate;
                if (settleResult.Outcome != DelayedTradeSettleOutcome.NoSession)
                    capturedAt = utcNow;
                // The settle stands, so the market shows no error, and nothing else would say a sink lacks the session.
                await ReportSinkFailures(
                    $"SettleSession({market.Code})",
                    settleResult.SessionDate,
                    settleResult.SinkFailures,
                    undelivered
                );
                error = await ReportUnread(
                    $"SettleSession({market.Code})",
                    settleResult.UnreadFiles
                );
                switch (settleResult.Outcome)
                {
                    case DelayedTradeSettleOutcome.Imported:
                    case DelayedTradeSettleOutcome.Rederived:
                    case DelayedTradeSettleOutcome.AlreadyImported:
                        settledDate = settleResult.SessionDate;
                        if (settleResult.SessionDate != null)
                        {
                            state.OwedSessions.Remove(settleResult.SessionDate.Value);
                            state.KeptOwedSessions.Remove(settleResult.SessionDate.Value);
                        }
                        break;
                    case DelayedTradeSettleOutcome.Refused:
                        error = $"settle refused: {settleResult.Refusal}";
                        break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                logger.LogError(exception, "{Market} delayed-trades settle failed", market.Code);
                await errorReporter.Report(
                    ErrorSource.DelayedTradeScraper,
                    $"SettleSession({market.Code})",
                    exception
                );
            }

            if (isParts)
            {
                if (
                    settleResult is
                    {
                        Outcome: DelayedTradeSettleOutcome.Imported
                            or DelayedTradeSettleOutcome.Rederived
                            or DelayedTradeSettleOutcome.AlreadyImported
                    }
                )
                {
                    // An older session than the target is a holiday unless the intraday polls saw the target's
                    // prints, in which case the venue has not flipped its file yet and the hourly settle stays alive.
                    var target = DelayedTradeSchedule.SettleTarget(localNow, options.Value);
                    var targetSeenIntraday =
                        settleResult.SessionDate < target
                        && await scope
                            .ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>()
                            .HasSessionCapture(market.Code, target, stoppingToken);
                    state.SettledThroughDate = DelayedTradeSchedule.SettledThrough(
                        state.SettledThroughDate,
                        settleResult.SessionDate,
                        target,
                        targetSeenIntraday,
                        settleResult.IsWhole
                    );
                }
            }
            else
            {
                var fallback = await EvaluateOwedSessionsAndFallback(
                    scope.ServiceProvider,
                    market,
                    source,
                    importer,
                    state,
                    settleResult,
                    localNow,
                    localDate,
                    undelivered,
                    utcNow,
                    stoppingToken
                );
                if (fallback.CapturedAt != null)
                    capturedAt ??= fallback.CapturedAt;
                settledDate = Later(settledDate, fallback.SettledDate);
                error ??= fallback.Error;
            }
        }
        else if (plan.RetryKeptFallback && !isParts)
        {
            state.LastSettleAttemptUtc = utcNow;
            var fallback = await EvaluateOwedSessionsAndFallback(
                scope.ServiceProvider,
                market,
                source,
                importer,
                state,
                settleResult: null,
                localNow,
                localDate,
                undelivered,
                utcNow,
                stoppingToken
            );
            if (fallback.CapturedAt != null)
                capturedAt ??= fallback.CapturedAt;
            settledDate = Later(settledDate, fallback.SettledDate);
            error ??= fallback.Error;
        }

        if (
            !isParts
            && (plan.Settle || plan.Recheck || plan.RetryKeptFallback || plan.RetryDeliveries)
        )
            await RedeliverSessions(
                importer,
                market,
                source,
                state,
                undelivered,
                utcNow,
                stoppingToken
            );

        if (plan.Intraday)
        {
            state.LastIntradayPollUtc = utcNow;
            DelayedTradeIntradayResult result = null;
            try
            {
                result = await importer.PollIntraday(market, source, utcNow, stoppingToken);
                if (result.Outcome != DelayedTradeIntradayOutcome.NoSession)
                    capturedAt = utcNow;
                var unread = await ReportUnread($"PollIntraday({market.Code})", result.UnreadFiles);
                error ??= unread;
                if (!isParts)
                    await UpdateStateAfterIntraday(
                        scope.ServiceProvider,
                        market,
                        state,
                        result,
                        localDate,
                        stoppingToken
                    );
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                error ??= exception.Message;
                logger.LogError(exception, "{Market} delayed-trades poll failed", market.Code);
                await errorReporter.Report(
                    ErrorSource.DelayedTradeScraper,
                    $"PollIntraday({market.Code})",
                    exception
                );
            }
            if (!isParts)
                await ResolveClosingPoll(
                    scope.ServiceProvider,
                    market,
                    state,
                    result,
                    localNow,
                    stoppingToken
                );
        }

        var registrations =
            scope.ServiceProvider.GetRequiredService<EquityMarketRegistrationRepository>();
        error ??= state.StaleNotice;
        await registrations.UpdateDelayedTradesStatus(
            market.Code,
            capturedAt,
            settledDate,
            error,
            DateTime.UtcNow,
            stoppingToken
        );
    }

    private async Task<(
        DateTime? CapturedAt,
        DateOnly? SettledDate,
        string Error
    )> EvaluateOwedSessionsAndFallback(
        IServiceProvider services,
        EquityMarket market,
        IDelayedTradeSource source,
        DelayedTradeImportService importer,
        DelayedTradeMarketState state,
        DelayedTradeSettleResult settleResult,
        DateTime localNow,
        DateOnly localDate,
        HashSet<DateOnly> undelivered,
        DateTime utcNow,
        CancellationToken stoppingToken
    )
    {
        var retentionDays = Math.Max(1, options.Value.ClosingSessionRetentionDays);
        var fromDate = localDate.AddDays(-retentionDays);
        var captures = services.GetRequiredService<DelayedTradeFileCaptureRepository>();
        var partitions = services.GetRequiredService<DelayedTradeImportPartitionRepository>();
        var skippedSessions = services.GetRequiredService<SkippedSessionService>();
        state.GapWorkPending = false;

        await ReportExpiredUnsettled(
            skippedSessions,
            importer,
            market,
            state,
            importer
                .ExpiredClosingSessions(market, localDate)
                .Concat(state.OwedSessions.Where(day => day < fromDate)),
            localDate,
            stoppingToken
        );

        var seen = await captures.GetSessionsSeenIntraday(
            market.Code,
            fromDate,
            localDate,
            stoppingToken
        );
        var markersInWindow = await partitions
            .GetByScope(DelayedTradeDataset.SettledBars, market.Code)
            .AsNoTracking()
            .Where(row => row.PartitionDate >= fromDate)
            .OrderBy(row => row.PartitionDate)
            .ToListAsync(stoppingToken);
        var markedSet = markersInWindow.Select(marker => marker.PartitionDate).ToHashSet();
        var partialMarkerDates = markersInWindow
            .Where(marker => marker.UnreadFileCount > 0)
            .Select(marker => marker.PartitionDate)
            .ToHashSet();

        state.OwedSessions.RemoveWhere(day => day < localDate);
        state.KeptOwedSessions.RemoveWhere(day => day < localDate);
        foreach (var day in seen)
        {
            if (!markedSet.Contains(day))
                state.OwedSessions.Add(day);
        }
        AddSessionsOnDisk(SessionStore, market, state, fromDate, localDate.AddDays(-1), markedSet);

        DateOnly? servedSession = settleResult
            is { Outcome: not DelayedTradeSettleOutcome.NoSession }
            ? settleResult.SessionDate
            : null;
        var owedDue = state
            .OwedSessions.Where(day =>
                day < localDate
                && DelayedTradeSchedule.FallbackDue(day, servedSession, localNow, market)
            )
            .OrderBy(day => day)
            .ToList();

        DateTime? capturedAt = null;
        DateOnly? fallbackSettledDate = null;
        DateOnly? latestWholeFallbackDate = null;
        string fallbackError = null;
        var lostDueSessions = new List<DateOnly>();
        var refusedDueSessions = new List<DateOnly>();

        if (owedDue.Count > 0)
        {
            IReadOnlyList<DelayedTradeFallbackEntry> entries = [];
            try
            {
                entries = await importer.SettleKeptSessions(
                    market,
                    source,
                    owedDue,
                    utcNow,
                    stoppingToken
                );
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                fallbackError = exception.Message;
                logger.LogError(
                    exception,
                    "{Market} fallback delayed-trades settle failed",
                    market.Code
                );
                await errorReporter.Report(
                    ErrorSource.DelayedTradeScraper,
                    $"SettleKeptSessions({market.Code})",
                    exception
                );
            }

            foreach (var entry in entries)
            {
                if (entry.Error != null)
                {
                    refusedDueSessions.Add(entry.SessionDate);
                    state.KeptOwedSessions.Add(entry.SessionDate);
                    fallbackError ??=
                        $"fallback settle {entry.SessionDate:yyyy-MM-dd} failed: {entry.Error.Message}";
                    await errorReporter.Report(
                        ErrorSource.DelayedTradeScraper,
                        $"SettleKeptSessions({market.Code}) {entry.SessionDate:yyyy-MM-dd}",
                        entry.Error
                    );
                    continue;
                }
                if (entry.KeptFileMissing)
                {
                    lostDueSessions.Add(entry.SessionDate);
                    state.KeptOwedSessions.Remove(entry.SessionDate);
                    continue;
                }
                var result = entry.Result;
                await ReportSinkFailures(
                    $"SettleKeptSessions({market.Code})",
                    entry.SessionDate,
                    result.SinkFailures,
                    undelivered
                );
                switch (result.Outcome)
                {
                    case DelayedTradeSettleOutcome.Imported:
                    case DelayedTradeSettleOutcome.Rederived:
                        state.OwedSessions.Remove(entry.SessionDate);
                        state.KeptOwedSessions.Remove(entry.SessionDate);
                        capturedAt ??= utcNow;
                        fallbackSettledDate = Later(fallbackSettledDate, entry.SessionDate);
                        if (result.IsWhole)
                            latestWholeFallbackDate = Later(
                                latestWholeFallbackDate,
                                entry.SessionDate
                            );
                        else
                            partialMarkerDates.Add(entry.SessionDate);

                        var completeness = result.IsWhole
                            ? "whole"
                            : $"partial ({result.UnreadFiles.Count} unread companion file(s))";
                        var cause =
                            servedSession > entry.SessionDate
                                ? $"skipped {entry.SessionDate:yyyy-MM-dd}"
                                : "is stale";
                        logger.LogWarning(
                            "{Market} previous-session file {Cause} (served {Served}); settled {Session} from kept closing file ({Completeness})",
                            market.Code,
                            cause,
                            servedSession,
                            entry.SessionDate,
                            completeness
                        );
                        // A whole kept file leaves nothing of the session missing, and StaleNotice still marks the market
                        // until the venue's own file arrives: only a partial settle is an error.
                        if (!result.IsWhole)
                            await errorReporter.Report(
                                ErrorSource.DelayedTradeScraper,
                                $"DelayedTradesFallback({market.Code})",
                                $"{market.Code} previous-session file {cause} (served {FormatSession(servedSession)}); settled {entry.SessionDate:yyyy-MM-dd} from kept closing file ({completeness}).",
                                null
                            );
                        break;
                    case DelayedTradeSettleOutcome.AlreadyImported:
                        state.OwedSessions.Remove(entry.SessionDate);
                        state.KeptOwedSessions.Remove(entry.SessionDate);
                        break;
                    case DelayedTradeSettleOutcome.Refused:
                        refusedDueSessions.Add(entry.SessionDate);
                        state.KeptOwedSessions.Add(entry.SessionDate);
                        fallbackError ??=
                            $"fallback settle {entry.SessionDate:yyyy-MM-dd} refused: {result.Refusal}";
                        break;
                }
            }
        }

        var store = SessionStore;
        foreach (
            var day in state.OwedSessions.Where(day =>
                day < localDate && !lostDueSessions.Contains(day)
            )
        )
        {
            if (ReadSafe(store, market.Code, day) != null)
                state.KeptOwedSessions.Add(day);
        }

        var currentUrls = await captures.GetCurrentSessionUrls(
            market.Code,
            fromDate,
            stoppingToken
        );
        await TrackOwed(skippedSessions, market, state, localDate, stoppingToken);
        var acknowledged = (
            await partitions
                .GetByScope(DelayedTradeDataset.SessionGap, market.Code)
                .Where(gap => gap.PartitionDate >= fromDate)
                .Select(gap => gap.PartitionDate)
                .ToListAsync(stoppingToken)
        ).ToHashSet();
        // Once the venue's own file of a later session settled whole, the venue has moved past a lost session: it is a
        // gap of the past, never a sign that today's file is stale. A partial or fallback-sourced later session proves
        // nothing, as the file may still flip to the lost one; a gap acknowledged before stays one whatever becomes of the
        // marker that proved it.
        foreach (var day in lostDueSessions.ToList())
        {
            var passedBy = markersInWindow.FirstOrDefault(marker =>
                marker.PartitionDate > day
                && marker.UnreadFileCount == 0
                && !IsFallbackMarker(marker, currentUrls)
            );
            if (passedBy == null && !acknowledged.Contains(day))
                continue;
            lostDueSessions.Remove(day);
            var gapError = await AcknowledgeSkipped(
                skippedSessions,
                market,
                state,
                day,
                passedBy,
                utcNow,
                stoppingToken
            );
            fallbackError ??= gapError;
        }
        await ClearRecoveredGaps(skippedSessions, market, state, stoppingToken);

        if (lostDueSessions.Count > 0)
        {
            if (lostDueSessions.Count(state.ReportedLostSessions.Add) > 0)
            {
                var dates = string.Join(
                    ", ",
                    lostDueSessions.Select(day => day.ToString("yyyy-MM-dd"))
                );
                var message =
                    $"{market.Code} previous-session file is stale (served {FormatSession(servedSession)}) and no kept closing file exists for owed session(s) {dates}.";
                logger.LogWarning(
                    "{Market} previous-session file is stale (served {Served}) and no kept closing file exists for owed session(s) {Sessions}",
                    market.Code,
                    servedSession,
                    dates
                );
                await errorReporter.Report(
                    ErrorSource.DelayedTradeScraper,
                    $"DelayedTradesStale({market.Code})",
                    message,
                    null
                );
            }
        }

        var latestMarker = await partitions.GetLatestMarker(
            DelayedTradeDataset.SettledBars,
            market.Code,
            stoppingToken
        );
        state.NewestMarkerFallbackDate = IsFallbackMarker(latestMarker, currentUrls)
            ? latestMarker.PartitionDate
            : null;

        if (lostDueSessions.Count > 0)
        {
            var dates = string.Join(
                ", ",
                lostDueSessions.Select(day => day.ToString("yyyy-MM-dd"))
            );
            state.StaleNotice =
                $"stale previous-session file (served {FormatSession(servedSession)}); no kept closing file for {dates}";
        }
        else if (state.NewestMarkerFallbackDate != null)
        {
            state.StaleNotice =
                $"stale previous-session file (served {FormatSession(servedSession)}); {state.NewestMarkerFallbackDate:yyyy-MM-dd} settled from closing file awaiting authoritative file";
        }
        else if (refusedDueSessions.Count > 0)
        {
            var dates = string.Join(
                ", ",
                refusedDueSessions.Select(day => day.ToString("yyyy-MM-dd"))
            );
            state.StaleNotice =
                $"stale previous-session file (served {FormatSession(servedSession)}); fallback settlement refused for {dates}";
        }
        else
        {
            state.StaleNotice = null;
        }

        var target = DelayedTradeSchedule.SettleTarget(localNow, options.Value);
        var targetStillOwed =
            state.OwedSessions.Contains(target) || partialMarkerDates.Contains(target);
        var primaryOk =
            settleResult is
            {
                Outcome: DelayedTradeSettleOutcome.Imported
                    or DelayedTradeSettleOutcome.Rederived
                    or DelayedTradeSettleOutcome.AlreadyImported
            };
        if (primaryOk)
        {
            var effectiveDate = Later(settleResult.SessionDate, latestWholeFallbackDate);
            var effectiveWhole =
                settleResult.IsWhole
                || (latestWholeFallbackDate != null && latestWholeFallbackDate >= target);
            state.SettledThroughDate = DelayedTradeSchedule.SettledThrough(
                state.SettledThroughDate,
                effectiveDate,
                target,
                targetStillOwed,
                effectiveWhole
            );
        }
        else if (latestWholeFallbackDate != null)
        {
            state.SettledThroughDate = Later(state.SettledThroughDate, latestWholeFallbackDate);
        }

        return (capturedAt, fallbackSettledDate, fallbackError);
    }

    private async Task UpdateStateAfterIntraday(
        IServiceProvider services,
        EquityMarket market,
        DelayedTradeMarketState state,
        DelayedTradeIntradayResult result,
        DateOnly localDate,
        CancellationToken stoppingToken
    )
    {
        var partitions = services.GetRequiredService<DelayedTradeImportPartitionRepository>();
        if (result.ExpiredClosingSessions.Count > 0)
        {
            await ReportExpiredUnsettled(
                services.GetRequiredService<SkippedSessionService>(),
                services.GetRequiredService<DelayedTradeImportService>(),
                market,
                state,
                result.ExpiredClosingSessions,
                localDate,
                stoppingToken
            );
        }

        if (result.SessionDate != null && result.Outcome != DelayedTradeIntradayOutcome.NoSession)
        {
            var sessionDay = result.SessionDate.Value;
            var isMarked =
                sessionDay < localDate
                && await partitions.GetMarker(
                    DelayedTradeDataset.SettledBars,
                    sessionDay,
                    market.Code,
                    stoppingToken
                ) != null;
            if (!isMarked)
            {
                state.OwedSessions.Add(sessionDay);
                if (result.KeptClosingSnapshot)
                    state.KeptOwedSessions.Add(sessionDay);
            }
        }
    }

    // Ends the day's closing polls once they have nothing left to bring; result is null for a poll that failed. A poll that
    // finds nothing of the day (no file, an empty one, or another session's) ends them only on a day nothing traded:
    // after trading it is a file the venue serves wrongly for a while, and is asked for again.
    private async Task ResolveClosingPoll(
        IServiceProvider services,
        EquityMarket market,
        DelayedTradeMarketState state,
        DelayedTradeIntradayResult result,
        DateTime localNow,
        CancellationToken stoppingToken
    )
    {
        var localDate = DateOnly.FromDateTime(localNow);
        var time = TimeOnly.FromDateTime(localNow);
        if (
            time <= DelayedTradeSchedule.CompletionTime(market, options.Value)
            || state.ClosingPollResolvedDate == localDate
        )
            return;
        try
        {
            var traded = await HasTraded(services, market, state, localDate, stoppingToken);
            var nothingOfTheDay = result switch
            {
                null => false,
                { Outcome: DelayedTradeIntradayOutcome.NoSession } => true,
                { SessionDate: null } => result.PrintCount == 0,
                _ => result.SessionDate != localDate,
            };
            if (nothingOfTheDay && !traded)
            {
                state.ClosingPollResolvedDate = localDate;
                return;
            }
            if (time < DelayedTradeSchedule.FinalRefreshTime(market, options.Value))
                return;
            if (
                result is { KeptClosingSnapshot: true, IsWhole: true }
                && result.SessionDate == localDate
            )
            {
                state.ClosingPollResolvedDate = localDate;
                return;
            }
            // A whole file kept earlier stands; what the refresh would add is worth a few polls, not the whole evening.
            if (ReadSafe(SessionStore, market.Code, localDate) is { IsWhole: true })
            {
                var earlier = state.FruitlessRefreshes;
                state.FruitlessRefreshes = (
                    localDate,
                    earlier.Day == localDate ? earlier.Count + 1 : 1
                );
                if (state.FruitlessRefreshes.Count < MaxFruitlessRefreshes)
                    return;
                logger.LogWarning(
                    "{Market} {Session}: no newer closing file after {Refreshes} refreshes; the one kept earlier stands",
                    market.Code,
                    localDate,
                    state.FruitlessRefreshes.Count
                );
                state.ClosingPollResolvedDate = localDate;
                return;
            }
            if (!DelayedTradeSchedule.IsLastClosingPoll(localNow))
                return;
            state.ClosingPollResolvedDate = localDate;
            if (!traded)
                return;
            var missing =
                ReadSafe(SessionStore, market.Code, localDate) == null
                    ? "without a closing file; the session"
                    : "with only a partial closing file; what its unread file printed";
            var message =
                $"{market.Code} session {localDate:yyyy-MM-dd} ended {missing} settles only if the venue's previous-session file brings it.";
            logger.LogWarning("{Report}", message);
            await errorReporter.Report(
                ErrorSource.DelayedTradeScraper,
                $"DelayedTradesClose({market.Code})",
                message,
                null
            );
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            // Unresolved, so the next poll decides again.
            logger.LogError(
                exception,
                "{Market} {Session}: the closing poll could not be judged",
                market.Code,
                localDate
            );
            await errorReporter.Report(
                ErrorSource.DelayedTradeScraper,
                $"DelayedTradesClose({market.Code})",
                exception.ToSummaryMessage(),
                exception.ToString()
            );
        }
    }

    // Whether anything says the market traded that day: this process's own polls, the kept file, a fetch in the ledger or a
    // reading of any listing. A failed save can lose one of them, and a restart the first.
    private async Task<bool> HasTraded(
        IServiceProvider services,
        EquityMarket market,
        DelayedTradeMarketState state,
        DateOnly day,
        CancellationToken stoppingToken
    ) =>
        state.OwedSessions.Contains(day)
        || ReadSafe(SessionStore, market.Code, day) != null
        || await services
            .GetRequiredService<DelayedTradeFileCaptureRepository>()
            .HasSessionCapture(market.Code, day, stoppingToken)
        || await services
            .GetRequiredService<LatestDelayedTradeRepository>()
            .GetByMarket(market.Code)
            .AnyAsync(reading => reading.SessionDate == day, stoppingToken);

    // Offers the sinks, from disk, the settled sessions they still lack, and reports one that is lost to them before its
    // file goes.
    private async Task RedeliverSessions(
        DelayedTradeImportService importer,
        EquityMarket market,
        IDelayedTradeSource source,
        DelayedTradeMarketState state,
        HashSet<DateOnly> undelivered,
        DateTime utcNow,
        CancellationToken stoppingToken
    )
    {
        state.LastDeliveryAttemptUtc = utcNow;
        try
        {
            var entries = await importer.RedeliverSessions(
                market,
                source,
                undelivered.ToHashSet(),
                utcNow,
                stoppingToken
            );
            foreach (var entry in entries)
            {
                await ReportSinkFailures(
                    $"RedeliverSessions({market.Code})",
                    entry.SessionDate,
                    entry.Failures,
                    entry.Loss == DelayedTradeDeliveryLoss.None ? undelivered : []
                );
                if (entry.Loss == DelayedTradeDeliveryLoss.None)
                    continue;
                var loss =
                    entry.Loss == DelayedTradeDeliveryLoss.Damaged
                        ? "was not delivered and its kept file could not be read back"
                        : $"was never delivered within {Math.Max(1, options.Value.ClosingSessionRetentionDays)} days";
                var message =
                    $"{market.Code} session {entry.SessionDate:yyyy-MM-dd} {loss}; what the session sinks derive from it stays missing.";
                logger.LogError("{Report}", message);
                await errorReporter.Report(
                    ErrorSource.DelayedTradeScraper,
                    $"DelayedTradesDelivery({market.Code})",
                    message,
                    null
                );
                if (await importer.DropLostDelivery(market, entry, stoppingToken))
                    continue;
                undelivered.Add(entry.SessionDate);
                logger.LogInformation(
                    "{Market} {Session}: another worker replaced the lost file meanwhile; it is still delivered",
                    market.Code,
                    entry.SessionDate
                );
            }
            state.DeliveriesPending = undelivered.Count > 0;
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            state.DeliveriesPending = true;
            logger.LogError(
                exception,
                "{Market}: kept sessions could not be delivered to the session sinks",
                market.Code
            );
            await errorReporter.Report(
                ErrorSource.DelayedTradeScraper,
                $"RedeliverSessions({market.Code})",
                exception.ToSummaryMessage(),
                exception.ToString()
            );
        }
    }

    // Reported as text: a sink's own timeout is a cancellation by type, which the exception overload drops.
    private async Task ReportSinkFailures(
        string operation,
        DateOnly? sessionDate,
        IReadOnlyList<DelayedTradeSinkFailure> failures,
        HashSet<DateOnly> undelivered
    )
    {
        if (failures.Count > 0 && sessionDate != null)
            undelivered.Add(sessionDate.Value);
        foreach (var failure in failures)
            await errorReporter.Report(
                ErrorSource.DelayedTradeScraper,
                $"{operation} sink {failure.Sink}",
                failure.Exception.ToSummaryMessage(),
                failure.Exception.ToString()
            );
    }

    // One day's failure leaves only that day to retry. Kept files past retention are dropped once every expired session is
    // accounted for, and the owed sessions of an earlier process are read back, so a restart loses none.
    private async Task ReportExpiredUnsettled(
        SkippedSessionService skippedSessions,
        DelayedTradeImportService importer,
        EquityMarket market,
        DelayedTradeMarketState state,
        IEnumerable<DateOnly> candidates,
        DateOnly localDate,
        CancellationToken stoppingToken
    )
    {
        var retentionDays = Math.Max(1, options.Value.ClosingSessionRetentionDays);
        var pending = state.UnacknowledgedExpiredSessions;
        pending.UnionWith(candidates);
        try
        {
            var owed = await skippedSessions.TrackOwed(market, pending, stoppingToken);
            pending.UnionWith(owed.Where(day => day < localDate.AddDays(-retentionDays)));
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            await ReportGapFailure(market, state, "tracking", exception);
        }
        foreach (var day in pending.Order().ToList())
        {
            state.OwedSessions.Remove(day);
            state.KeptOwedSessions.Remove(day);
            try
            {
                await skippedSessions.AcknowledgeExpired(market, day, retentionDays, stoppingToken);
                pending.Remove(day);
            }
            catch (Exception exception)
                when (exception is not OperationCanceledException
                    || !stoppingToken.IsCancellationRequested
                )
            {
                await ReportGapFailure(market, state, $"{day:yyyy-MM-dd}", exception);
            }
        }
        if (pending.Count == 0)
            importer.PruneClosingSessions(market, localDate);
    }

    private async Task TrackOwed(
        SkippedSessionService skippedSessions,
        EquityMarket market,
        DelayedTradeMarketState state,
        DateOnly localDate,
        CancellationToken stoppingToken
    )
    {
        try
        {
            await skippedSessions.TrackOwed(
                market,
                state.OwedSessions.Where(day => day < localDate),
                stoppingToken
            );
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            await ReportGapFailure(market, state, "tracking", exception);
        }
    }

    // Returns the error the market's row shows when the gap could not be recorded or a daily bar could not be filled.
    private async Task<string> AcknowledgeSkipped(
        SkippedSessionService skippedSessions,
        EquityMarket market,
        DelayedTradeMarketState state,
        DateOnly day,
        DelayedTradeImportPartition passedBy,
        DateTime utcNow,
        CancellationToken stoppingToken
    )
    {
        try
        {
            var result = await skippedSessions.AcknowledgeSkipped(
                market,
                day,
                passedBy,
                utcNow,
                stoppingToken
            );
            if (result.BarFailures.Count == 0)
                return null;
            await ReportGapFailure(market, state, $"{day:yyyy-MM-dd}", result.BarFailures[0]);
            return $"{result.BarFailures.Count} provisional daily bar(s) of skipped session {day:yyyy-MM-dd} failed: {result.BarFailures[0].Message}";
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            await ReportGapFailure(market, state, $"{day:yyyy-MM-dd}", exception);
            return $"skipped session {day:yyyy-MM-dd} could not be recorded: {exception.Message}";
        }
    }

    private async Task ClearRecoveredGaps(
        SkippedSessionService skippedSessions,
        EquityMarket market,
        DelayedTradeMarketState state,
        CancellationToken stoppingToken
    )
    {
        try
        {
            await skippedSessions.ClearRecovered(market, stoppingToken);
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            await ReportGapFailure(market, state, "recovery", exception);
        }
    }

    // Reported as text: a database command's own timeout can be a cancellation by type, which the exception overload drops.
    private async Task ReportGapFailure(
        EquityMarket market,
        DelayedTradeMarketState state,
        string subject,
        Exception exception
    )
    {
        state.GapWorkPending = true;
        logger.LogError(exception, "{Market} session gap {Subject} failed", market.Code, subject);
        await errorReporter.Report(
            ErrorSource.DelayedTradeScraper,
            $"SessionGap({market.Code}) {subject}",
            exception.ToSummaryMessage(),
            exception.ToString()
        );
    }

    // The kept closing file of a session, or null when none verifies or the disk cannot be read.
    private KeptDelayedTradeSession ReadSafe(
        DelayedTradeSessionFileStore store,
        string marketCode,
        DateOnly sessionDate
    ) => OnDisk(marketCode, () => store.Read(marketCode, sessionDate), null);

    private IReadOnlyList<DateOnly> DaysSafe(
        DelayedTradeSessionFileStore store,
        string marketCode
    ) => OnDisk(marketCode, () => store.Days(marketCode), []);

    private bool HasDeliveriesSafe(string marketCode) =>
        OnDisk(
            marketCode,
            () => new DelayedTradeDeliveryStore(CacheRoot).Days(marketCode).Count > 0,
            true
        );

    private TValue OnDisk<TValue>(string marketCode, Func<TValue> read, TValue unreadable)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                exception,
                "{Market}: kept delayed-trade sessions could not be inspected on disk",
                marketCode
            );
            return unreadable;
        }
    }

    private static bool IsFallbackMarker(
        DelayedTradeImportPartition marker,
        IReadOnlySet<string> currentSessionUrls
    ) =>
        marker != null
        && (
            currentSessionUrls.Contains(marker.SourceUrl)
            || marker.SourceUrl.Contains("/CURRENT_TRADING_DAY/", StringComparison.Ordinal)
        );

    private static DateOnly? Later(DateOnly? left, DateOnly? right) =>
        left == null ? right
        : right == null ? left
        : left > right ? left
        : right;

    private static string FormatSession(DateOnly? day) =>
        day == null ? "none" : day.Value.ToString("yyyy-MM-dd");

    // An unreadable page or a refused session ends the pass and leaves its date due; only an unexpected fault is reported.
    private async Task RunSessionResultsRepair(
        EquityMarket market,
        DateTime utcNow,
        CancellationToken stoppingToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var source = scope
            .ServiceProvider.GetServices<ISessionResultsSource>()
            .FirstOrDefault(candidate => candidate.SourceKey == market.SessionResultsSource);
        if (source == null)
        {
            logger.LogWarning(
                "{Market} names session-results source {Source}, which is not registered",
                market.Code,
                market.SessionResultsSource
            );
            return;
        }
        try
        {
            var pass = await scope
                .ServiceProvider.GetRequiredService<SessionResultsRepairService>()
                .Repair(market, source, utcNow, stoppingToken);
            if (pass.Error != null)
                logger.LogWarning(
                    "{Market} session-results repair stopped after {Requested} dates ({Marked} marked): {Error}",
                    market.Code,
                    pass.Requested,
                    pass.Marked,
                    pass.Error
                );
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            logger.LogError(exception, "{Market} session-results repair failed", market.Code);
            await errorReporter.Report(
                ErrorSource.DelayedTradeScraper,
                $"SessionResultsRepair({market.Code})",
                exception
            );
        }
    }

    // The retired-line source must serve both the venue's session tables (the short names) and its per-instrument
    // archive. An unreadable page ends the pass and leaves its line due; only an unexpected fault is reported.
    private async Task RunRetiredLines(
        EquityMarket market,
        DateTime utcNow,
        CancellationToken stoppingToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var history = scope
            .ServiceProvider.GetServices<IInstrumentHistorySource>()
            .FirstOrDefault(candidate => candidate.SourceKey == market.RetiredLineSource);
        var sessions = scope
            .ServiceProvider.GetServices<ISessionResultsSource>()
            .FirstOrDefault(candidate => candidate.SourceKey == market.RetiredLineSource);
        if (history == null || sessions == null)
        {
            logger.LogWarning(
                "{Market} names retired-line source {Source}, which is not registered for both session tables and instrument histories",
                market.Code,
                market.RetiredLineSource
            );
            return;
        }
        try
        {
            var pass = await scope
                .ServiceProvider.GetRequiredService<RetiredLineService>()
                .Run(market, sessions, history, utcNow, stoppingToken);
            if (pass.Error != null)
                logger.LogWarning(
                    "{Market} retired-line pass stopped after {Requested} requests ({Stored} stored, {Refused} refused): {Error}",
                    market.Code,
                    pass.Requested,
                    pass.Stored,
                    pass.Refused,
                    pass.Error
                );
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                || !stoppingToken.IsCancellationRequested
            )
        {
            logger.LogError(exception, "{Market} retired-line pass failed", market.Code);
            await errorReporter.Report(
                ErrorSource.DelayedTradeScraper,
                $"RetiredLines({market.Code})",
                exception
            );
        }
    }

    // A companion file that failed is reported, and named on the market's row, while every other line of the session
    // is read; one still holding another session is waited for and reported nowhere.
    private async Task<string> ReportUnread(
        string operation,
        IReadOnlyList<DelayedTradeUnreadFile> unreadFiles
    )
    {
        string error = null;
        foreach (var unread in unreadFiles.Where(unread => unread.Failure != null))
        {
            await errorReporter.Report(
                ErrorSource.DelayedTradeScraper,
                $"{operation} {unread.SourceUrl}",
                unread.Failure.ToSummaryMessage(),
                unread.Failure.ToString()
            );
            error ??= $"{unread.SourceUrl} not read: {unread.Failure.Message}";
        }
        return error;
    }

    private DelayedTradeMarketState State(string code)
    {
        if (!_states.TryGetValue(code, out var state))
        {
            state = new DelayedTradeMarketState();
            _states[code] = state;
        }
        return state;
    }
}
