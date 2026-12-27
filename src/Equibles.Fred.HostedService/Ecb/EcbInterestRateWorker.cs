using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Fred.HostedService.Configuration;
using Equibles.Worker;

namespace Equibles.Fred.HostedService.Ecb;

// Reads the ECB's euro-area policy rates, €STR, AAA government spot yield curve and EU 10-year convergence bond yields
// on the FRED lane's cadence. The ECB needs no key, so it runs whether or not a FRED key is configured.
public class EcbInterestRateWorker : BaseScraperWorker
{
    protected override string WorkerName => "ECB interest rates";
    private readonly TimeSpan _sleepInterval;

    protected override TimeSpan SleepInterval => _sleepInterval;
    protected override ErrorSource ErrorSource => ErrorSource.FredScraper;

    // A brief ECB outage backs off and recovers silently; only one that outlasts three cycles writes its Errors row.
    protected override int ErrorReportThreshold => 3;
    protected override bool SkipStartupCycleWhenFresh => true;

    public EcbInterestRateWorker(
        ILogger<EcbInterestRateWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<FredScraperOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _sleepInterval = TimeSpan.FromHours(options.Value.SleepIntervalHours);
    }

    protected override Task DoWork(CancellationToken stoppingToken) =>
        RunImport<EcbInterestRateImportService>(stoppingToken);
}
