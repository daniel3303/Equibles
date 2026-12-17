using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Configuration;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Replaces the damaged text of earnings releases from their retained pages (see
/// <see cref="FilingTextReplacementService"/>), a few at a time. Once none is left a cycle is two queries.
/// </summary>
public class FilingTextReplacementWorker : BaseScraperWorker
{
    private readonly FilingTextReplacementOptions _options;

    protected override string WorkerName => "Filing text replacement";

    protected override TimeSpan SleepInterval => TimeSpan.FromHours(6);

    protected override TimeSpan ContinuationInterval =>
        TimeSpan.FromSeconds(_options.DrainIntervalSeconds);

    protected override ErrorSource ErrorSource => ErrorSource.DocumentScraper;

    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(20);

    public FilingTextReplacementWorker(
        ILogger<FilingTextReplacementWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<FilingTextReplacementOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _options = options.Value;
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            Logger.LogDebug("Filing text replacement disabled; skipping cycle.");
            return;
        }

        await using var scope = ScopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<FilingTextReplacementService>();
        var result = await service.ReplaceBatch(stoppingToken);

        // A batch where nothing finished is a file store that does not answer, so the next one waits the long
        // interval instead of using up every filing's tries.
        if (
            result.Yielded
            || (
                result.Processed >= _options.BatchSize
                && result.Deferred.GetValueOrDefault(FilingTextDeferral.NotFinished)
                    < result.Processed
            )
        )
            RequestImmediateContinuation();

        Logger.LogInformation(
            "Filing text replacement cycle complete. Replaced: {Replaced}, Deferred: {Deferred}, Yielded: {Yielded}.",
            result.Replaced,
            string.Join(", ", result.Deferred.Select(d => $"{d.Key} {d.Value}")),
            result.Yielded
        );
    }
}
