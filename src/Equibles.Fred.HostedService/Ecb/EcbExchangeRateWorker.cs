using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Fred.HostedService.Configuration;
using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Fred.HostedService.Ecb;

// Reads the ECB's euro reference rates on the FRED lane's cadence. The ECB needs no key, so it runs whether or not a
// FRED key is configured.
public class EcbExchangeRateWorker : BaseScraperWorker
{
    protected override string WorkerName => "ECB exchange rates";
    private readonly TimeSpan _sleepInterval;

    protected override TimeSpan SleepInterval => _sleepInterval;
    protected override ErrorSource ErrorSource => ErrorSource.FredScraper;

    // A brief ECB outage backs off and recovers silently; only one that outlasts three cycles writes its Errors row.
    protected override int ErrorReportThreshold => 3;
    protected override bool SkipStartupCycleWhenFresh => true;

    public EcbExchangeRateWorker(
        ILogger<EcbExchangeRateWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<FredScraperOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _sleepInterval = TimeSpan.FromHours(options.Value.SleepIntervalHours);
    }

    protected override Task DoWork(CancellationToken stoppingToken) =>
        RunImport<EcbExchangeRateImportService>(stoppingToken);
}
