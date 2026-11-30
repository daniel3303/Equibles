using Equibles.Core.Configuration;
using Equibles.CorporateActions.BusinessLogic;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Worker;
using Equibles.Yahoo.HostedService.Configuration;
using Equibles.Yahoo.HostedService.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Yahoo.HostedService;

public class YahooPriceScraperWorker : BaseScraperWorker
{
    private readonly WorkerOptions _workerOptions;
    private bool _ohlcRepairComplete;

    // Issuer-only dividends from captures before listing attribution are re-read once per
    // process; an issuer the source no longer serves is not retried until the next start.
    private const int DividendRecaptureBatchSize = 100;
    private readonly HashSet<Guid> _dividendRecaptureAttempted = [];
    private bool _dividendRecaptureComplete;
    private const int SplitResettleBatchSize = 10;
    private readonly HashSet<Guid> _splitResettleAttempted = [];
    private bool _splitResettleComplete;

    // Finite repair: every minor-unit (pence) dividend was refused before YahooDividendCapture, and the
    // cohort empties as payers are captured. Retire it once a completed pass leaves only listings the
    // source cannot serve.
    private const int MinorUnitDividendBatchSize = 200;
    private readonly HashSet<Guid> _minorUnitDividendAttempted = [];
    private bool _minorUnitDividendComplete;

    protected override string WorkerName => "Yahoo price scraper";
    protected override TimeSpan SleepInterval { get; }
    protected override ErrorSource ErrorSource => ErrorSource.YahooPriceScraper;

    public YahooPriceScraperWorker(
        ILogger<YahooPriceScraperWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<YahooPriceScraperOptions> options,
        IOptions<WorkerOptions> workerOptions
    )
        : base(logger, scopeFactory, errorReporter)
    {
        SleepInterval = TimeSpan.FromHours(options.Value.SleepIntervalHours);
        _workerOptions = workerOptions.Value;
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();

        // Cold-start guard (GH-851): skip + retry soon if CompanySync hasn't
        // populated CommonStock yet, instead of a 0-stock no-op then 24h sleep.
        var tickerMapService = scope.ServiceProvider.GetRequiredService<TickerMapService>();
        var tickerMap = await tickerMapService.Build(_workerOptions.TickersToSync, stoppingToken);
        if (tickerMap.Count == 0)
        {
            Logger.LogInformation(
                "Yahoo price scraper: tracked stock universe is empty (company sync pending) — skipping; will retry soon"
            );
            RequestRetrySoon();
            return;
        }

        var importService = scope.ServiceProvider.GetRequiredService<YahooPriceImportService>();
        await importService.ImportUsPrices(stoppingToken);

        // Historical corruption is repaired in bounded batches after current prices, so cleanup
        // never queues the time-sensitive daily pass behind old work. Once a scan finds no more
        // rows, keep the result in memory and avoid a table scan on every quiet cycle. A restart
        // intentionally verifies the invariant once more.
        if (!_ohlcRepairComplete)
            _ohlcRepairComplete = await importService.RepairInvalidOhlc(stoppingToken);
        if (!_dividendRecaptureComplete)
        {
            var recapture =
                scope.ServiceProvider.GetRequiredService<UnattributedDividendRecaptureManager>();
            var attempted = await recapture.RecaptureNext(
                _dividendRecaptureAttempted,
                DividendRecaptureBatchSize,
                stoppingToken
            );
            _dividendRecaptureAttempted.UnionWith(attempted);
            _dividendRecaptureComplete = attempted.Count == 0;
        }
        // Splits captured before splits recorded their listing: a finite cohort no writer adds to.
        // One re-read per issuer and process lets the replacement settle what its evidence can.
        if (!_splitResettleComplete)
        {
            var attempted = await importService.ResettleUnattributedSplits(
                _splitResettleAttempted,
                SplitResettleBatchSize,
                stoppingToken
            );
            _splitResettleAttempted.UnionWith(attempted);
            _splitResettleComplete = attempted.Count == 0;
        }
        if (!_minorUnitDividendComplete)
        {
            var attempted = await importService.RecaptureMinorUnitDividends(
                _minorUnitDividendAttempted,
                MinorUnitDividendBatchSize,
                stoppingToken
            );
            _minorUnitDividendAttempted.UnionWith(attempted);
            _minorUnitDividendComplete = attempted.Count == 0;
        }
    }
}
