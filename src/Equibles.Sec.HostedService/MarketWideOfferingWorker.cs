using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Runs one <see cref="MarketWideOfferingLane"/> through the <see cref="MarketWideOfferingWalker"/>:
/// hourly once history is read, so a day's notices land soon after its index is final, and in
/// back-to-back bounded cycles while history remains, each yielding the shared SEC budget between
/// cycles to the time-sensitive scrapers.
/// </summary>
public abstract class MarketWideOfferingWorker<TLane> : BaseScraperWorker
    where TLane : MarketWideOfferingLane
{
    private readonly IConfiguration _configuration;

    protected MarketWideOfferingWorker(
        ILogger logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IConfiguration configuration
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _configuration = configuration;
    }

    /// <summary>Notices read per cycle while history remains.</summary>
    protected abstract int DocumentsPerCycle { get; }

    protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);

    protected override ErrorSource ErrorSource => ErrorSource.ExemptOfferingSweep;

    protected override bool SkipStartupCycleWhenFresh => true;

    protected override bool ValidateConfiguration() =>
        ValidateSecContactEmail(_configuration, WorkerName, treatWhitespaceAsAbsent: true);

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var lane = scope.ServiceProvider.GetRequiredService<TLane>();
        var walker = scope.ServiceProvider.GetRequiredService<MarketWideOfferingWalker>();

        var result = await walker.Walk(lane, DateTime.UtcNow, DocumentsPerCycle, stoppingToken);

        // An outage holds the cursor on its day; the next hourly cycle reads it again.
        if (result.MoreQueued && !result.Stopped)
            RequestImmediateContinuation();
    }
}
