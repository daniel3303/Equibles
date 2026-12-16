using Equibles.Core.Calendars;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Fred.HostedService.Configuration;
using Equibles.Fred.HostedService.Services;
using Equibles.Integrations.Fred;
using Equibles.Integrations.Fred.Contracts;
using Equibles.Worker;
using Microsoft.Extensions.Options;

namespace Equibles.Fred.HostedService;

public class FredScraperWorker : BaseScraperWorker
{
    // The series the release of _refreshedDay has reached, which its later passes skip.
    private DateOnly _refreshedDay;
    private readonly HashSet<string> _refreshedSeries = new(StringComparer.OrdinalIgnoreCase);
    private int _failedCheckPasses;
    private bool _checkFailureReported;

    protected override string WorkerName => "FRED scraper";
    protected override TimeSpan SleepInterval { get; }
    protected override ErrorSource ErrorSource => ErrorSource.FredScraper;

    // An import aborts on a FRED outage page; a brief one backs off and recovers silently,
    // and only an outage that outlasts three cycles writes its single Errors row.
    protected override int ErrorReportThreshold => 3;
    protected override bool SkipStartupCycleWhenFresh => true;

    public FredScraperWorker(
        ILogger<FredScraperWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<FredScraperOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        SleepInterval = TimeSpan.FromHours(options.Value.SleepIntervalHours);
    }

    protected override bool ValidateConfiguration()
    {
        using var scope = ScopeFactory.CreateScope();
        var fredClient = scope.ServiceProvider.GetRequiredService<IFredClient>();
        if (!fredClient.IsConfigured)
        {
            Logger.LogWarning(
                "FRED Scraper stopped: FRED__ApiKey not configured. Set it in your .env file."
            );
            return false;
        }
        return true;
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await RunImport<FredImportService>(stoppingToken);
        await RunImport<FredReleaseCalendarImportService>(stoppingToken);
    }

    // The release checks run here, between sweeps, so they never import a series while the sweep
    // does. The wait ends at the sweep; a release day's window before then is checked every
    // CheckInterval while any series waits for a print.
    protected override async Task WaitForNextCycle(
        TimeSpan interval,
        CancellationToken stoppingToken
    )
    {
        var sweepAt = UtcNow() + interval;
        var releaseDays = await ReadReleaseDays(sweepAt, stoppingToken);
        var earliest = UtcNow();
        while (
            FredReleaseWindow.NextCheck(earliest, releaseDays) is { } checkAt && checkAt < sweepAt
        )
        {
            await DelayUntil(checkAt, stoppingToken);
            var releaseDay = UsMarketCalendar.EasternDate(checkAt);
            earliest = UtcNow();
            if (earliest >= sweepAt || earliest >= FredReleaseWindow.ClosesAt(releaseDay))
                continue;

            var waiting = await CheckReleaseSeries(releaseDay, stoppingToken);
            earliest = waiting
                ? UtcNow() + FredReleaseWindow.CheckInterval
                : FredReleaseWindow.ClosesAt(releaseDay);
        }
        await DelayUntil(sweepAt, stoppingToken);
    }

    /// <summary>Current instant; a protected seam so tests can pin "now".</summary>
    protected virtual DateTimeOffset UtcNow() => DateTimeOffset.UtcNow;

    /// <summary>A plain delay; a protected seam so tests can advance their clock instead.</summary>
    protected virtual Task Delay(TimeSpan wait, CancellationToken stoppingToken) =>
        Task.Delay(wait, stoppingToken);

    // Keep weekday checks active if the scheduled calendar cannot be read.
    protected virtual async Task<IReadOnlyList<DateOnly>> ReadReleaseDays(
        DateTimeOffset sweepAt,
        CancellationToken stoppingToken
    )
    {
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var checks = scope.ServiceProvider.GetRequiredService<FredReleaseCheckService>();
            return await checks.ReleaseDays(
                UsMarketCalendar.EasternDate(UtcNow()),
                UsMarketCalendar.EasternDate(sweepAt),
                stoppingToken
            );
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            Logger.LogWarning(
                ex,
                "{Worker} could not read the release calendar; using weekday release windows",
                WorkerName
            );
            return FredReleaseCheckService
                .Weekdays(
                    UsMarketCalendar.EasternDate(UtcNow()),
                    UsMarketCalendar.EasternDate(sweepAt)
                )
                .ToList();
        }
    }

    // One pass over the day's waiting series; true while any still waits. A failed pass counts as
    // waiting so the next one retries; an outage page only logs, as the sweep reports outages, and
    // any other failure reports once per streak at the sweep's ErrorReportThreshold.
    protected virtual async Task<bool> CheckReleaseSeries(
        DateOnly releaseDay,
        CancellationToken stoppingToken
    )
    {
        if (_refreshedDay != releaseDay)
        {
            _refreshedDay = releaseDay;
            _refreshedSeries.Clear();
        }

        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var checks = scope.ServiceProvider.GetRequiredService<FredReleaseCheckService>();
            var waiting = await checks.Check(releaseDay, _refreshedSeries, stoppingToken);
            _failedCheckPasses = 0;
            _checkFailureReported = false;
            return waiting;
        }
        catch (FredUnavailableException ex)
        {
            Logger.LogWarning(
                "FRED unavailable during the release checks ({Reason}); checking again next pass",
                ex.Message
            );
            return true;
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            _failedCheckPasses++;
            if (_failedCheckPasses >= ErrorReportThreshold && !_checkFailureReported)
            {
                _checkFailureReported = true;
                Logger.LogError(ex, "{Worker} release checks keep failing", WorkerName);
                await ErrorReporter.Report(ErrorSource, $"{WorkerName}.ReleaseChecks", ex);
            }
            else
            {
                Logger.LogWarning(ex, "{Worker} release check pass failed", WorkerName);
            }
            return true;
        }
    }

    private Task DelayUntil(DateTimeOffset until, CancellationToken stoppingToken)
    {
        var wait = until - UtcNow();
        return wait > TimeSpan.Zero ? Delay(wait, stoppingToken) : Task.CompletedTask;
    }
}
