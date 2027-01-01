using Equibles.Core.Calendars;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Worker;

namespace Equibles.Fred.HostedService.NewYorkFed;

internal sealed class NewYorkFedNowcastWorker(
    ILogger<NewYorkFedNowcastWorker> logger,
    IServiceScopeFactory scopeFactory,
    ErrorReporter errorReporter,
    TimeProvider clock = null
) : BaseScraperWorker(logger, scopeFactory, errorReporter)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    protected override string WorkerName => "New York Fed staff nowcast";
    protected override ErrorSource ErrorSource => ErrorSource.FredScraper;
    protected override TimeSpan SleepInterval => TimeSpan.FromDays(1);
    protected override int ErrorReportThreshold => 3;
    protected override TimeSpan ErrorBackoffInterval => TimeSpan.FromHours(1);
    protected override TimeSpan MaxErrorBackoffInterval => TimeSpan.FromHours(12);

    protected override Task DoWork(CancellationToken stoppingToken) =>
        RunImport<NewYorkFedNowcastImportService>(stoppingToken);

    protected override Task WaitForNextCycle(TimeSpan interval, CancellationToken stoppingToken)
    {
        if (interval != SleepInterval)
            return Task.Delay(interval, _clock, stoppingToken);

        // Fridays use the same slot as the daily catch-up, after the publisher's usual 12:45 ET release.
        var now = _clock.GetUtcNow();
        var local = UsMarketCalendar.ToEastern(now);
        var date = DateOnly.FromDateTime(local.DateTime);
        var slot = new TimeOnly(13, 15);
        var next = TimeOnly.FromDateTime(local.DateTime) < slot ? date : date.AddDays(1);
        var nextUtc = TimeZoneInfo.ConvertTimeToUtc(
            next.ToDateTime(slot),
            UsMarketCalendar.EasternTimeZone
        );
        return Task.Delay(nextUtc - now.UtcDateTime, _clock, stoppingToken);
    }
}
