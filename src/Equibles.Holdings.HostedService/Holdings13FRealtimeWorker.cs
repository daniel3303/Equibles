using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Equibles.Holdings.HostedService;

/// <summary>
/// Near-real-time 13F-HR ingestion worker. Runs in parallel with the quarterly
/// <see cref="HoldingsScraperWorker"/>: this surfaces freshly filed 13F-HRs
/// within hours, while the bulk data set remains the authoritative source that
/// reconciles everything at quarter end. Both paths write through the same
/// import pipeline and upsert key, so the later bulk import updates rather than
/// duplicates anything this worker inserted.
/// </summary>
public class Holdings13FRealtimeWorker : BaseScraperWorker
{
    // Minimum lookback so the worker always re-sweeps recent days even when
    // the quarterly data set is up to date (catches late/amended filings).
    protected virtual int MinLookbackDays => 7;

    // Once a watermark exists, every cycle still re-sweeps this many recent days
    // so late/amended filings (which carry a fresh accession) are picked up even
    // after the watermark has advanced past their report period.
    internal const int TrailingReSweepDays = 14;
    internal const int CatchUpWindowDays = 7;
    private const int FilingsPerCycle = 100;
    internal static readonly TimeSpan BacklogRetryInterval = TimeSpan.FromSeconds(5);

    // Identifies this worker's row in RealtimeSweepState.
    internal const string WorkerStateName = HoldingsImportCoverage.SweepWorkerName;

    // Daily indexes change once a day; a backlog wakes this worker every few seconds.
    internal static readonly TimeSpan DiscoveryInterval = TimeSpan.FromHours(1);

    private readonly WorkerOptions _workerOptions;
    private readonly IConfiguration _configuration;
    private readonly HoldingsSweepVacuum _sweepVacuum = new();
    private DateTime? _nextRecoveryAt;
    private bool _hasMoreFilings;
    private bool _storedReplaysRestated;

    // True from start and after a replay request until a sweep completes: the daily-index sweep
    // then runs even inside its interval. Every other wake (a queued filing, a due retry, a
    // backlog) only recovers until the sweep is due.
    private bool _sweepRequested = true;

    // When the sweep is next owed after a cycle that skipped it, so a run of recovery wakes
    // cannot keep pushing the sweep a full interval away.
    private DateTime? _sweepDueAt;

    protected override string WorkerName => "13F real-time ingestion";
    protected override TimeSpan SleepInterval => TimeSpan.FromHours(6);
    protected override ErrorSource ErrorSource => ErrorSource.HoldingsScraper;
    protected override bool PacedOnStartup => false;

    /// <summary>How often a sleeping worker looks for filings that fell due in the queue.</summary>
    protected virtual TimeSpan RecoveryRecheckInterval => TimeSpan.FromMinutes(5);

    public Holdings13FRealtimeWorker(
        ILogger<Holdings13FRealtimeWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<WorkerOptions> workerOptions,
        IConfiguration configuration
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _workerOptions = workerOptions.Value;
        _configuration = configuration;
    }

    protected override async Task WaitForNextCycle(
        TimeSpan interval,
        CancellationToken stoppingToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var signal = scope.ServiceProvider.GetRequiredService<HoldingsRealtimeReplaySignal>();
        if (_hasMoreFilings && BacklogRetryInterval < interval)
            interval = BacklogRetryInterval;
        if (_nextRecoveryAt.HasValue)
        {
            var untilRecovery = _nextRecoveryAt.Value - DateTime.UtcNow;
            if (untilRecovery < BacklogRetryInterval)
                untilRecovery = BacklogRetryInterval;
            if (untilRecovery < interval)
                interval = untilRecovery;
        }
        if (_sweepDueAt is { } sweepDueAt)
        {
            var untilSweep = sweepDueAt - DateTime.UtcNow;
            if (untilSweep < BacklogRetryInterval)
                untilSweep = BacklogRetryInterval;
            if (untilSweep < interval)
                interval = untilSweep;
        }
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var requested = signal.WaitAsync(wait.Token);
        var recovery = signal.WaitForRecoveryAsync(wait.Token);
        var elapsed = Task.Delay(interval, wait.Token);
        // The signal is only the fast path: a writer that queues filings without it would
        // otherwise leave them waiting for the whole interval.
        while (true)
        {
            var recheck = Task.Delay(RecoveryRecheckInterval, wait.Token);
            await Task.WhenAny(requested, recovery, elapsed, recheck);
            if (requested.IsCompleted || recovery.IsCompleted || elapsed.IsCompleted)
                break;
            if (await HasDueRecovery(stoppingToken))
                break;
        }
        _sweepRequested = _sweepRequested || requested.IsCompletedSuccessfully;
        await wait.CancelAsync();
    }

    private async Task<bool> HasDueRecovery(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var now = DateTime.UtcNow;
            return await scope
                .ServiceProvider.GetRequiredService<HoldingsImportFailureRepository>()
                .GetAll()
                .AnyAsync(row => row.ResolvedAt == null && row.NextAttemptAt <= now, stoppingToken);
        }
        catch (Exception exception)
        {
            // The wait runs outside the cycle's error handling, so a throw here would end the worker.
            if (!stoppingToken.IsCancellationRequested)
                Logger.LogWarning(exception, "13F recovery queue could not be read while waiting");
            return false;
        }
    }

    protected override bool ValidateConfiguration() =>
        ValidateSecContactEmail(
            _configuration,
            "13F real-time ingestion",
            treatWhitespaceAsAbsent: true
        );

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        var sweepContinues = _hasMoreFilings;
        _hasMoreFilings = false;
        _sweepDueAt = null;
        var startDate = _workerOptions.MinSyncDate ?? new DateTime(2020, 1, 1);
        var minReportDate = DateOnly.FromDateTime(startDate);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        await using var scope = ScopeFactory.CreateAsyncScope();
        var failures = scope.ServiceProvider.GetRequiredService<HoldingsImportFailureRepository>();
        if (!_storedReplaysRestated)
        {
            // Once per start: the rows an older release queued, before recovery ranks them.
            var restated = await failures.RestateStoredReplays(stoppingToken);
            _storedReplaysRestated = true;
            if (restated > 0)
                Logger.LogInformation(
                    "Restated {Count} pending 13F recoveries of stored filings as ordered replays",
                    restated
                );
        }
        await scope
            .ServiceProvider.GetRequiredService<HoldingsImportRecoveryService>()
            .Recover(minReportDate, stoppingToken);
        var stateRepo = scope.ServiceProvider.GetRequiredService<RealtimeSweepStateRepository>();
        var ingestionService =
            scope.ServiceProvider.GetRequiredService<Realtime13FIngestionService>();

        var state = await stateRepo.GetByWorker(WorkerStateName).FirstOrDefaultAsync(stoppingToken);
        // False while a rewound sweep is still more than one window behind today.
        var sweepReachesToday =
            state != null
            && ComputeWindowEnd(
                today,
                ComputeWindowStart(today, state.SweptThrough, TrailingReSweepDays, 0)
            ) >= today;
        if (state != null && !sweepReachesToday)
            await QueueFilingsAheadOfSweep(stateRepo, ingestionService, today, stoppingToken);

        _nextRecoveryAt = await failures
            .GetAll()
            .Where(row => row.ResolvedAt == null)
            .MinAsync(row => (DateTime?)row.NextAttemptAt, stoppingToken);
        // Only a filing not stored yet holds the sweep back: stored filings awaiting a replay
        // would otherwise keep every new filing waiting behind a days-long queue.
        var now = DateTime.UtcNow;
        if (await failures.GetWithheld().AnyAsync(row => row.NextAttemptAt <= now, stoppingToken))
        {
            Logger.LogInformation("13F due recovery remains; deferring daily-index catch-up");
            // A sweep that yielded mid-window still owes its remainder after this recovery.
            _hasMoreFilings = sweepContinues;
            await _sweepVacuum.RunIfDue(true, now, scope.ServiceProvider, stoppingToken);
            return;
        }
        // A replay backlog wakes this worker every few seconds, a queued filing at once and a
        // retry within minutes. A sweep that already reaches today repeats on its own interval
        // instead of re-reading the same daily indexes on each of those wakes.
        if (
            sweepReachesToday
            && !sweepContinues
            && !_sweepRequested
            && now - state.UpdatedAt < SleepInterval
        )
        {
            _sweepDueAt = state.UpdatedAt + SleepInterval;
            await _sweepVacuum.RunIfDue(false, now, scope.ServiceProvider, stoppingToken);
            return;
        }

        // Cold start (no watermark) backfills the season via the quarter-floor
        // lookback; once a watermark exists we only resume from it plus the
        // trailing re-sweep, so steady-state cycles fetch ~14 days, not ~90.
        var firstRunLookbackDays = state == null ? await ComputeLookbackDays(startDate, today) : 0;
        var windowStart = ComputeWindowStart(
            today,
            state?.SweptThrough,
            TrailingReSweepDays,
            firstRunLookbackDays
        );
        // Every accession completion needs a durable version, including the first sweep.
        if (state == null)
        {
            await stateRepo.SaveProgress(WorkerStateName, null, windowStart, stoppingToken);
            state = await stateRepo
                .GetByWorker(WorkerStateName)
                .AsNoTracking()
                .SingleAsync(stoppingToken);
            if (state.SweptThrough < windowStart)
                windowStart = state.SweptThrough;
        }
        var windowEnd = ComputeWindowEnd(today, windowStart);
        var lookbackDays = windowEnd.DayNumber - windowStart.DayNumber + 1;

        Logger.LogInformation(
            "13F real-time ingestion sweeping {LookbackDays} days of EDGAR daily index (from {Start:yyyy-MM-dd})",
            lookbackDays,
            windowStart
        );

        var result = await ingestionService.IngestRecentFilings(
            windowEnd,
            lookbackDays,
            minReportDate,
            stoppingToken,
            state,
            FilingsPerCycle
        );

        if (result.HoldingsMayHaveChanged)
            _sweepVacuum.RecordWrites(DateTime.UtcNow);

        // Advance the watermark only past days that swept cleanly: a throttled or
        // failed day holds it back so the gap is re-swept next cycle.
        var newWatermark = ComputeNextWatermark(windowEnd, result.EarliestFailedDate);
        _hasMoreFilings = result.HasMoreFilings || windowEnd < today;
        _nextRecoveryAt = await scope
            .ServiceProvider.GetRequiredService<HoldingsImportFailureRepository>()
            .GetAll()
            .Where(row => row.ResolvedAt == null)
            .MinAsync(row => (DateTime?)row.NextAttemptAt, stoppingToken);
        var saved = await stateRepo.SaveProgress(
            WorkerStateName,
            state,
            newWatermark,
            stoppingToken
        );
        if (saved == 0)
        {
            Logger.LogInformation(
                "13F sweep progress superseded by a concurrent identity rescan; replay remains pending"
            );
            return;
        }

        // A sweep that yielded stays owed, so a faulted next cycle cannot drop its remainder.
        _sweepRequested = _hasMoreFilings;
        Logger.LogInformation(
            "13F real-time ingestion cycle complete: {Count} filings processed, swept through {Watermark:yyyy-MM-dd}",
            result.FilingsImported,
            newWatermark
        );

        await _sweepVacuum.RunIfDue(
            _hasMoreFilings,
            DateTime.UtcNow,
            scope.ServiceProvider,
            stoppingToken
        );
    }

    /// <summary>
    /// While the sweep cannot reach today this cycle, queues the newest days' unstored filings
    /// for recovery and records how far that discovery read.
    /// </summary>
    private async Task QueueFilingsAheadOfSweep(
        RealtimeSweepStateRepository stateRepo,
        Realtime13FIngestionService ingestionService,
        DateOnly today,
        CancellationToken stoppingToken
    )
    {
        var discovery = await stateRepo
            .GetByWorker(HoldingsImportCoverage.DiscoveryWorkerName)
            .AsNoTracking()
            .FirstOrDefaultAsync(stoppingToken);
        if (discovery != null && DateTime.UtcNow - discovery.UpdatedAt < DiscoveryInterval)
            return;
        var earliestFailedDate = await ingestionService.QueueUnseenFilings(
            today,
            TrailingReSweepDays + 1,
            stoppingToken
        );
        await stateRepo.SaveProgress(
            HoldingsImportCoverage.DiscoveryWorkerName,
            discovery,
            ComputeNextWatermark(today, earliestFailedDate),
            stoppingToken
        );
    }

    /// <summary>
    /// The first daily-index date to sweep. With no watermark (cold start) it
    /// goes back <paramref name="firstRunLookbackDays"/> days. With a watermark
    /// it resumes from it, but never covers fewer than the trailing re-sweep
    /// window so recent late/amended filings are always re-checked.
    /// </summary>
    internal static DateOnly ComputeWindowStart(
        DateOnly today,
        DateOnly? watermark,
        int trailingDays,
        int firstRunLookbackDays
    )
    {
        if (!watermark.HasValue)
            return today.AddDays(-(Math.Max(firstRunLookbackDays, 1) - 1));

        var trailingStart = today.AddDays(-trailingDays);
        return watermark.Value < trailingStart ? watermark.Value : trailingStart;
    }

    internal static DateOnly ComputeWindowEnd(DateOnly today, DateOnly windowStart) =>
        today.DayNumber - windowStart.DayNumber + 1 > TrailingReSweepDays + 1
            ? windowStart.AddDays(CatchUpWindowDays - 1)
            : today;

    /// <summary>
    /// The watermark to persist after a cycle: today when every day swept
    /// cleanly, otherwise the day before the earliest failed day so it (and
    /// everything older that was skipped) is re-swept next cycle.
    /// </summary>
    internal static DateOnly ComputeNextWatermark(DateOnly today, DateOnly? earliestFailedDate) =>
        earliestFailedDate.HasValue ? earliestFailedDate.Value.AddDays(-1) : today;

    /// <summary>
    /// Computes how many days of EDGAR daily index to sweep by finding the
    /// end date of the latest quarterly bulk data set that has been processed.
    /// The realtime worker covers the gap from that end date until today.
    /// </summary>
    private async Task<int> ComputeLookbackDays(DateTime startDate, DateOnly today)
    {
        var allFileNames = HoldingsDataSetClient.GetDataSetFileNames(startDate);
        if (allFileNames.Count == 0)
            return EffectiveMinLookback(today, MinLookbackDays);

        await using var scope = ScopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<ProcessedDataSetRepository>();

        var processedFileNames = await repo.GetAll().Select(p => p.FileName).ToListAsync();

        var processedSet = new HashSet<string>(
            processedFileNames,
            StringComparer.OrdinalIgnoreCase
        );

        // Walk the file names in reverse (most recent first) to find the latest
        // processed data set whose coverage end date we can parse.
        DateOnly? latestEndDate = null;
        for (var i = allFileNames.Count - 1; i >= 0; i--)
        {
            if (!processedSet.Contains(allFileNames[i]))
                continue;

            var endDate = ParseDataSetEndDate(allFileNames[i]);
            if (endDate.HasValue)
            {
                latestEndDate = endDate.Value;
                break;
            }
        }

        if (!latestEndDate.HasValue)
            return EffectiveMinLookback(today, MinLookbackDays);

        // Sweep from the day after the last bulk data set's coverage ends
        var gap = today.DayNumber - latestEndDate.Value.DayNumber;
        return Math.Max(gap, EffectiveMinLookback(today, MinLookbackDays));
    }

    /// <summary>
    /// The lookback floor. When no processed bulk data set is available to
    /// measure from (fresh deploy, reset volume, or the startup race against
    /// <see cref="HoldingsScraperWorker"/>'s backfill), a flat 7-day window
    /// would skip a whole filing season's worth of submissions: 13F filers
    /// have 45 days after a quarter end to submit, so a window narrower than
    /// the gap to the latest completed quarter end misses on-time filings.
    /// Flooring at that gap keeps the current season covered regardless of
    /// tracking state, and makes the backfill race harmless.
    /// </summary>
    internal static int EffectiveMinLookback(DateOnly today, int minLookbackDays) =>
        Math.Max(minLookbackDays, today.DayNumber - LatestQuarterEnd(today).DayNumber);

    /// <summary>
    /// The end of the calendar quarter immediately preceding the one that
    /// contains <paramref name="today"/> — the latest 13F reporting period
    /// whose 45-day filing window is open (filings only appear after a period
    /// ends). Dates in Jan–Mar return the previous year's 31 Dec.
    /// </summary>
    internal static DateOnly LatestQuarterEnd(DateOnly today)
    {
        const int monthsPerQuarter = 3;
        var endMonth = (today.Month - 1) / monthsPerQuarter * monthsPerQuarter; // 0, 3, 6, 9
        return endMonth == 0
            ? new DateOnly(today.Year - 1, 12, 31)
            : new DateOnly(today.Year, endMonth, DateTime.DaysInMonth(today.Year, endMonth));
    }

    /// <summary>
    /// Extracts the coverage end date from a data set file name.
    /// New format: "01dec2025-28feb2026_form13f.zip" → 2026-02-28
    /// Old format: "2023q4_form13f.zip" → 2023-12-31
    /// </summary>
    internal static DateOnly? ParseDataSetEndDate(string fileName)
    {
        var name = fileName.Replace("_form13f.zip", "", StringComparison.OrdinalIgnoreCase);

        // New format: "01dec2025-28feb2026"
        var dashIndex = name.IndexOf('-');
        if (dashIndex > 0 && dashIndex < name.Length - 1)
        {
            var endPart = name[(dashIndex + 1)..];
            return TryParseDatePart(endPart);
        }

        // Old format: "2023q4"
        if (
            name.Length == 6
            && name[4] == 'q'
            && int.TryParse(name[..4], out var year)
            && int.TryParse(name[5..], out var quarter)
            && quarter is >= 1 and <= 4
            && year is >= 1 and <= 9999
        )
        {
            var endMonth = quarter * 3;
            return new DateOnly(year, endMonth, DateTime.DaysInMonth(year, endMonth));
        }

        return null;
    }

    private static DateOnly? TryParseDatePart(string part)
    {
        // Expected: "28feb2026" (ddMMMyyyy)
        if (part.Length < 9)
            return null;

        if (!int.TryParse(part[..2], out var day))
            return null;

        var monthStr = part[2..5].ToLowerInvariant();
        var monthNumber = monthStr switch
        {
            "jan" => 1,
            "feb" => 2,
            "mar" => 3,
            "apr" => 4,
            "may" => 5,
            "jun" => 6,
            "jul" => 7,
            "aug" => 8,
            "sep" => 9,
            "oct" => 10,
            "nov" => 11,
            "dec" => 12,
            _ => 0,
        };
        if (monthNumber == 0)
            return null;

        if (!int.TryParse(part[5..], out var year) || year is < 1 or > 9999)
            return null;

        if (day < 1 || day > DateTime.DaysInMonth(year, monthNumber))
            return null;

        return new DateOnly(year, monthNumber, day);
    }
}
