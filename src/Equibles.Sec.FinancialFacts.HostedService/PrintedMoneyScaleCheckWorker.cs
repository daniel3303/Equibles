using System.Diagnostics;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService.Configuration;
using Equibles.Sec.FinancialFacts.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.FinancialFacts.HostedService;

/// <summary>
/// Records whether the units European reports print agree with the scale of their money tags (see
/// <see cref="PrintedMoneyScaleCheckService"/>). Once every report is recorded a cycle is one query; a new
/// <see cref="PrintedMoneyScale.Version"/> fills the work again.
/// </summary>
public class PrintedMoneyScaleCheckWorker : BaseScraperWorker
{
    private static readonly TimeSpan ShortestPause = TimeSpan.FromSeconds(5);

    private readonly PrintedMoneyScaleCheckOptions _options;
    private readonly Stopwatch _batch = new();

    // Scanned once per process, for the order of the backlog. Null until a scan succeeds.
    private List<Guid> _conflicting;

    protected override string WorkerName => "Printed money scale check";

    protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);

    // From the start of one batch to the next, so the pace holds whatever a batch takes.
    protected override TimeSpan ContinuationInterval
    {
        get
        {
            var rest = TimeSpan.FromSeconds(_options.DrainIntervalSeconds) - _batch.Elapsed;
            return rest > ShortestPause ? rest : ShortestPause;
        }
    }

    protected override ErrorSource ErrorSource => ErrorSource.FinancialFactsScraper;

    // The extraction sweep has the first turn after a release.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(20);

    // A report's markup tree takes many times its size in memory.
    protected override bool UsesCycleGate => true;

    public PrintedMoneyScaleCheckWorker(
        ILogger<PrintedMoneyScaleCheckWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<PrintedMoneyScaleCheckOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _options = options.Value;
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            Logger.LogDebug("Printed money scale check disabled; skipping cycle.");
            return;
        }

        _batch.Restart();
        await ScanConflicts(stoppingToken);
        await using var scope = ScopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<PrintedMoneyScaleCheckService>();
        var result = await service.CheckBatch(_conflicting ?? [], stoppingToken);

        // A deletion after selection says nothing about the backlog. A batch with no progress can mean the file
        // store is down, so wait the long interval before spending more attempts.
        if (result.Selected >= _options.BatchSize && result.Judged + result.PerShareObserved > 0)
            RequestImmediateContinuation();

        var totals = await service.Totals(stoppingToken);
        Logger.LogInformation(
            "Printed money scale check cycle complete. Judged: {Judged}, Contradicted: {Contradicted}, NotJudged: {NotJudged}. Per-share reads: {PerShareObserved}, not judged: {PerShareNotJudged}. Recorded at rule version {Version}: {TotalAgrees} agree, {TotalContradicted} contradicted, {TotalMixed} mixed, {TotalSilent} silent, {TotalNotJudged} not judged.",
            result.Judged,
            result.Contradicted,
            result.NotJudged,
            result.PerShareObserved,
            result.PerShareNotJudged,
            PrintedMoneyScale.Version,
            totals.GetValueOrDefault(PrintedMoneyScaleVerdict.Agrees),
            totals.GetValueOrDefault(PrintedMoneyScaleVerdict.Contradicted),
            totals.GetValueOrDefault(PrintedMoneyScaleVerdict.Mixed),
            totals.GetValueOrDefault(PrintedMoneyScaleVerdict.Silent),
            totals.GetValueOrDefault(PrintedMoneyScaleVerdict.NotJudged)
        );
    }

    // Only the order depends on it, so a scan that fails is tried again next cycle and the newest reports go first.
    private async Task ScanConflicts(CancellationToken stoppingToken)
    {
        if (_conflicting != null)
            return;
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            _conflicting = await scope
                .ServiceProvider.GetRequiredService<PrintedMoneyScaleCheckService>()
                .ConflictingReports(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            Logger.LogWarning(
                ex,
                "Scan for European reports whose totals contradict each other failed; the newest reports go first."
            );
        }
    }
}
