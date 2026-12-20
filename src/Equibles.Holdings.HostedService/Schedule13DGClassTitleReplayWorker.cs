using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Configuration;

namespace Equibles.Holdings.HostedService;

/// <summary>
/// Runs <see cref="Schedule13DGClassTitleReplayService"/> until every stored 13D/13G filing has a
/// title outcome. Its requests go behind every other SEC request of the process. Remove it, with
/// its service, once production has no filing unread and none waiting for a retry.
/// </summary>
public class Schedule13DGClassTitleReplayWorker : BaseScraperWorker
{
    // At least three minutes of reads on the shared SEC limiter; the worker continues at once while more are due.
    internal const int FilingsPerCycle = 1000;

    private readonly IConfiguration _configuration;

    protected override string WorkerName => "13D/13G class title replay";

    // Short, so an outage that ended a pass costs the drain half an hour at most.
    protected override TimeSpan SleepInterval => TimeSpan.FromMinutes(30);
    protected override ErrorSource ErrorSource => ErrorSource.HoldingsScraper;
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(5);

    public Schedule13DGClassTitleReplayWorker(
        ILogger<Schedule13DGClassTitleReplayWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IConfiguration configuration
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _configuration = configuration;
    }

    protected override bool ValidateConfiguration() =>
        ValidateSecContactEmail(
            _configuration,
            "13D/13G class title replay",
            treatWhitespaceAsAbsent: true
        );

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var replay =
            scope.ServiceProvider.GetRequiredService<Schedule13DGClassTitleReplayService>();
        if (await replay.ReplayTitles(FilingsPerCycle, stoppingToken))
            RequestImmediateContinuation();
    }
}
