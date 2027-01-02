using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.FinancialFacts.HostedService;

public sealed class FilingPresentationReplayWorker(
    ILogger<FilingPresentationReplayWorker> logger,
    IServiceScopeFactory scopeFactory,
    ErrorReporter errorReporter,
    IOptions<FilingPresentationReplayOptions> options
) : BaseScraperWorker(logger, scopeFactory, errorReporter)
{
    protected override string WorkerName => "Inline filing presentation replay";
    protected override ErrorSource ErrorSource => ErrorSource.FinancialFactsScraper;
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(20);
    protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);
    protected override TimeSpan ContinuationInterval => TimeSpan.FromSeconds(30);
    protected override bool UsesCycleGate => true;

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        var batchSize = options.Value.BatchSize;
        if (batchSize <= 0)
            return;

        await using var scope = ScopeFactory.CreateAsyncScope();
        var replay = scope.ServiceProvider.GetRequiredService<FilingPresentationReplay>();
        var (selected, completed) = await replay.Run(batchSize, stoppingToken);
        if (selected == batchSize && completed > 0)
            RequestImmediateContinuation();

        Logger.LogInformation(
            "Inline filing presentation replay selected {Selected} reports and finished {Completed}.",
            selected,
            completed
        );
    }
}
