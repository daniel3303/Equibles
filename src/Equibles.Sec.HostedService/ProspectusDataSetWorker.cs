using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Keeps the fee tables of SEC's prospectus data sets imported. SEC posts a month shortly after it
/// ends, so a daily check is ample; a cold start drains the history a few archives per cycle through
/// the shared SEC limiter.
/// </summary>
public class ProspectusDataSetWorker : BaseScraperWorker
{
    // A quarter's archive is 35 to 60 MB; two per cycle keeps one cycle's download modest.
    internal const int MaxDataSetsPerCycle = 2;

    private readonly IConfiguration _configuration;

    protected override string WorkerName => "Prospectus data set import";
    protected override TimeSpan SleepInterval => TimeSpan.FromHours(24);
    protected override ErrorSource ErrorSource => ErrorSource.ProspectusDataSets;

    // Staggered behind the time-sensitive SEC scrapers and the N-CEN data sets.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(14);

    // A deploy inside the daily interval skips the startup cycle instead of re-reading the catalogue.
    protected override bool SkipStartupCycleWhenFresh => true;

    public ProspectusDataSetWorker(
        ILogger<ProspectusDataSetWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IConfiguration configuration
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _configuration = configuration;
    }

    protected override bool ValidateConfiguration() =>
        ValidateSecContactEmail(_configuration, WorkerName, treatWhitespaceAsAbsent: true);

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var moreQueued = await scope
            .ServiceProvider.GetRequiredService<ProspectusDataSetImportService>()
            .ImportPending(MaxDataSetsPerCycle, stoppingToken);
        if (moreQueued)
            RequestImmediateContinuation();
    }
}
