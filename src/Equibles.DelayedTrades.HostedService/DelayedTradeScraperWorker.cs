using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.BusinessLogic.RetiredLines;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.BusinessLogic.SessionResults;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.DelayedTrades;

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
            var state = State(market.Code);
            var plan = DelayedTradeSchedule.Plan(
                market,
                DelayedTradeClock.Zone(market),
                utcNow,
                options.Value,
                state,
                readsParts.GetValueOrDefault(market.DelayedTradeSource)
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

    private async Task RunMarket(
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
        var importer = scope.ServiceProvider.GetRequiredService<DelayedTradeImportService>();
        string error = null;
        DateTime? capturedAt = null;
        DateOnly? settledDate = null;

        if (plan.Settle || plan.Recheck)
        {
            state.LastSettleAttemptUtc = utcNow;
            if (plan.Recheck)
                state.LastRecheckDate = DelayedTradeClock.LocalDate(
                    utcNow,
                    DelayedTradeClock.Zone(market)
                );
            try
            {
                var result = await importer.SettleSession(
                    market,
                    source,
                    plan.Rederive,
                    utcNow,
                    stoppingToken
                );
                if (result.Outcome != DelayedTradeSettleOutcome.NoSession)
                    capturedAt = utcNow;
                // The settle stands, so the market shows no error; what a sink derives from the session is
                // lost once the venue rotates the file, and nothing else would say so. Reported as text:
                // a sink's own timeout is a cancellation by type, which the exception overload drops.
                foreach (var failure in result.SinkFailures)
                    await errorReporter.Report(
                        ErrorSource.DelayedTradeScraper,
                        $"SettleSession({market.Code}) sink {failure.Sink}",
                        failure.Exception.ToSummaryMessage(),
                        failure.Exception.ToString()
                    );
                error = await ReportUnread($"SettleSession({market.Code})", result.UnreadFiles);
                switch (result.Outcome)
                {
                    case DelayedTradeSettleOutcome.Imported:
                    case DelayedTradeSettleOutcome.Rederived:
                    case DelayedTradeSettleOutcome.AlreadyImported:
                        // An older session than the target is a holiday unless the intraday polls saw the target's
                        // prints, in which case the venue has not flipped its file yet and the hourly settle stays alive.
                        var target = DelayedTradeSchedule.SettleTarget(
                            DelayedTradeClock.Local(utcNow, DelayedTradeClock.Zone(market)),
                            options.Value
                        );
                        var targetSeenIntraday =
                            result.SessionDate < target
                            && await scope
                                .ServiceProvider.GetRequiredService<DelayedTradeFileCaptureRepository>()
                                .HasSessionCapture(market.Code, target, stoppingToken);
                        state.SettledThroughDate = DelayedTradeSchedule.SettledThrough(
                            state.SettledThroughDate,
                            result.SessionDate,
                            target,
                            targetSeenIntraday,
                            result.IsWhole
                        );
                        settledDate = result.SessionDate;
                        break;
                    case DelayedTradeSettleOutcome.Refused:
                        error = $"settle refused: {result.Refusal}";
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
        }

        if (plan.Intraday)
        {
            state.LastIntradayPollUtc = utcNow;
            try
            {
                var result = await importer.PollIntraday(market, source, utcNow, stoppingToken);
                if (result.Outcome != DelayedTradeIntradayOutcome.NoSession)
                    capturedAt = utcNow;
                var unread = await ReportUnread($"PollIntraday({market.Code})", result.UnreadFiles);
                error ??= unread;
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
        }

        var registrations =
            scope.ServiceProvider.GetRequiredService<EquityMarketRegistrationRepository>();
        var row = await registrations.GetByCode(market.Code, stoppingToken);
        if (row == null)
            return;
        if (capturedAt != null)
            row.DelayedTradesCapturedAt = capturedAt;
        if (settledDate != null)
            row.DelayedTradesSessionDate = settledDate;
        row.DelayedTradesLastError = error is { Length: > 1000 } ? error[..1000] : error;
        row.UpdatedAt = DateTime.UtcNow;
        await registrations.SaveChanges();
    }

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
