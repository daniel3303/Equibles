using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.GovernmentContracts.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.GovernmentContracts.HostedService;

/// <summary>
/// Keeps the federal subcontract pairs current: asks USAspending for a fiscal year of subaward
/// reports, reads it once generated, and reads the parties' recipient profiles in between.
/// </summary>
public class GovernmentSubcontractsWorker : BaseScraperWorker
{
    protected override string WorkerName => "Government subcontracts";

    // A download takes hours to generate, so a cycle mostly asks whether it is ready.
    protected override TimeSpan SleepInterval => TimeSpan.FromMinutes(30);
    protected override ErrorSource ErrorSource => ErrorSource.GovernmentContractsScraper;

    // USAspending has bad spells of minutes; only a streak of failed cycles is worth an error.
    protected override int ErrorReportThreshold => 3;
    protected override bool SkipStartupCycleWhenFresh => true;

    public GovernmentSubcontractsWorker(
        ILogger<GovernmentSubcontractsWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter
    )
        : base(logger, scopeFactory, errorReporter) { }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var import =
            scope.ServiceProvider.GetRequiredService<GovernmentSubcontractsImportService>();
        await import.Import(stoppingToken);
        if (import.BacklogRemains)
            RequestImmediateContinuation();
    }
}
