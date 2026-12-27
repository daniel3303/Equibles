using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Configuration;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Runs <see cref="IssuerRegistrantProfileRefreshService"/> in the worker process, so it shares the
/// single SEC rate limiter with the other EDGAR scrapers. While full batches are due (a cold start)
/// the next batch follows after the continuation pause; afterwards each hourly cycle finds only the
/// profiles that aged out, and a restart picks the queue up where it stopped. Once a day it also
/// runs <see cref="DepartedFilerYearEndService"/> and, on success and explicit opt-in, a bounded
/// <see cref="ClassDistributionReview"/> of chart payments against contemporaneous reports.
/// </summary>
public class IssuerRegistrantProfileRefreshWorker : BaseScraperWorker
{
    // One submissions request each; the pause between batches yields the shared request budget.
    internal const int IssuersPerCycle = 2000;

    private readonly IConfiguration _configuration;

    private readonly DailyPass _departedYearEnds = new(TimeSpan.FromHours(1));

    private Guid? _lastDividend;

    protected override string WorkerName => "Issuer registrant profile refresh";
    protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);
    protected override ErrorSource ErrorSource => ErrorSource.DocumentScraper;

    // Staggered behind the filing scraper (5 minutes) and the EDGAR backfills (9-13 minutes).
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(15);

    protected override bool SkipStartupCycleWhenFresh => true;

    public IssuerRegistrantProfileRefreshWorker(
        ILogger<IssuerRegistrantProfileRefreshWorker> logger,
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
        var run = await scope
            .ServiceProvider.GetRequiredService<IssuerRegistrantProfileRefreshService>()
            .Run(IssuersPerCycle, stoppingToken);
        if (run.MoreDue)
            RequestImmediateContinuation();

        await RunDailyPass(
            TimeProvider.System,
            token =>
                scope.ServiceProvider.GetRequiredService<DepartedFilerYearEndService>().Run(token),
            (services, after, token) =>
                services.GetRequiredService<ClassDistributionReview>().Run(after, token),
            stoppingToken
        );
    }

    internal async Task RunDailyPass(
        TimeProvider clock,
        Func<CancellationToken, Task<bool>> refreshYearEnds,
        Func<IServiceProvider, Guid?, CancellationToken, Task<Guid?>> reviewDistributions,
        CancellationToken stoppingToken
    )
    {
        // A report that changes a departed filer's year end arrives no faster than daily, and an
        // SEC outage must not be retried on the profile queue's own continuation.
        if (!_departedYearEnds.IsDue(clock.GetUtcNow().UtcDateTime))
            return;
        var completed = await refreshYearEnds(stoppingToken);
        _departedYearEnds.Record(completed, clock.GetUtcNow().UtcDateTime);

        // The review can reclassify stored payments. A missing or malformed opt-in must leave
        // them alone without interrupting the profile or year-end refresh.
        if (
            completed
            && bool.TryParse(_configuration["ClassDistributionReview:Enabled"], out var enabled)
            && enabled
        )
        {
            await using var review = ScopeFactory.CreateAsyncScope();
            _lastDividend = await reviewDistributions(
                review.ServiceProvider,
                _lastDividend,
                stoppingToken
            );
        }
    }

    /// <summary>
    /// When a once-a-day pass runs next: on the first cycle of a new UTC day after it completed,
    /// or once the retry pause has passed after it was interrupted.
    /// </summary>
    internal sealed class DailyPass(TimeSpan retryAfter)
    {
        private DateOnly? _completedOn;
        private DateTime _notBefore = DateTime.MinValue;

        public bool IsDue(DateTime utcNow) =>
            _completedOn != DateOnly.FromDateTime(utcNow) && utcNow >= _notBefore;

        public void Record(bool completed, DateTime utcNow)
        {
            if (completed)
                _completedOn = DateOnly.FromDateTime(utcNow);
            else
                _notBefore = utcNow + retryAfter;
        }
    }
}
