using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Equibles.Holdings.HostedService;

/// <summary>
/// Reads the quarterly 13F archives for the numbers no record holds. It runs apart from the Holdings
/// scraper, whose cycle a replay can stretch to days, and never delays its rescans.
/// </summary>
public class CusipArchiveEvidenceWorker(
    ILogger<CusipArchiveEvidenceWorker> logger,
    IServiceScopeFactory scopeFactory,
    ErrorReporter errorReporter,
    IOptions<WorkerOptions> workerOptions,
    IConfiguration configuration
) : BaseScraperWorker(logger, scopeFactory, errorReporter)
{
    protected override string WorkerName => "CUSIP archive evidence";
    protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);
    protected override ErrorSource ErrorSource => ErrorSource.HoldingsScraper;

    // After the first list of candidates, which the CUSIP evidence worker makes.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(15);
    protected override TimeSpan NotReadyRetryInterval => TimeSpan.FromMinutes(10);
    protected override TimeSpan ContinuationInterval => TimeSpan.FromMinutes(5);

    protected override bool ValidateConfiguration() =>
        ValidateSecContactEmail(
            configuration,
            "CUSIP archive evidence",
            treatWhitespaceAsAbsent: true
        );

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        var oldestArchive = workerOptions.Value.MinSyncDate ?? new DateTime(2020, 1, 1);
        await using (var reading = ScopeFactory.CreateAsyncScope())
        {
            var backlog = await reading
                .ServiceProvider.GetRequiredService<CusipArchiveEvidenceService>()
                .Read(oldestArchive, stoppingToken);
            if (backlog == null)
                RequestRetrySoon();
            else if (backlog.Value)
                RequestImmediateContinuation();
        }
        // Apart from the reads, so that its saves can never store what a failed one left behind.
        await using var comparing = ScopeFactory.CreateAsyncScope();
        await comparing
            .ServiceProvider.GetRequiredService<CusipHolderContinuityService>()
            .Refresh(oldestArchive, stoppingToken);
        await comparing
            .ServiceProvider.GetRequiredService<LateCusipQuarterService>()
            .Refresh(stoppingToken);
        if (
            await comparing
                .ServiceProvider.GetRequiredService<LatePositionService>()
                .Refresh(oldestArchive, stoppingToken)
        )
            RequestImmediateContinuation();
    }
}
