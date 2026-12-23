using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.BusinessLogic.TableLoss;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Records which stored earnings releases lost table figures or headings (see
/// <see cref="FilingTableLossCheckService"/>). Once every filing is recorded a cycle is one query; a new
/// <see cref="FilingTableLossDetector.Version"/> fills the work again.
/// </summary>
public class FilingTableLossCheckWorker : BaseScraperWorker
{
    private readonly FilingTableLossCheckOptions _options;

    protected override string WorkerName => "Filing table loss check";

    protected override TimeSpan SleepInterval => TimeSpan.FromHours(6);

    protected override TimeSpan ContinuationInterval =>
        TimeSpan.FromSeconds(_options.DrainIntervalSeconds);

    protected override ErrorSource ErrorSource => ErrorSource.DocumentScraper;

    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(15);

    public FilingTableLossCheckWorker(
        ILogger<FilingTableLossCheckWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<FilingTableLossCheckOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _options = options.Value;
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            Logger.LogDebug("Filing table loss check disabled; skipping cycle.");
            return;
        }

        await using var scope = ScopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<FilingTableLossCheckService>();
        var result = await service.CheckBatch(stoppingToken);

        // A batch where nothing could be read is a file store that does not answer, so the next one waits the
        // long interval instead of using up every filing's tries.
        if (
            result.Yielded
            || (result.Checked >= _options.BatchSize && result.NotCompared < result.Checked)
        )
            RequestImmediateContinuation();

        var totals = await service.Totals(stoppingToken);
        Logger.LogInformation(
            "Filing table loss check cycle complete. Checked: {Checked}, Damaged: {Damaged}, Ambiguous: {Ambiguous}, NotCompared: {NotCompared}, Yielded: {Yielded}. Recorded at detector version {Version}: {TotalClean} clean, {TotalDamaged} damaged, {TotalAmbiguous} ambiguous, {TotalNotCompared} not compared.",
            result.Checked,
            result.Damaged,
            result.Ambiguous,
            result.NotCompared,
            result.Yielded,
            FilingTableLossDetector.Version,
            totals.GetValueOrDefault(FilingTableLossOutcome.Clean),
            totals.GetValueOrDefault(FilingTableLossOutcome.Damaged),
            totals.GetValueOrDefault(FilingTableLossOutcome.Ambiguous),
            totals.GetValueOrDefault(FilingTableLossOutcome.NotCompared)
        );
    }
}
