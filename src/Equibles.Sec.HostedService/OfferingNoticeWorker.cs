using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Reads Regulation Crowdfunding and Form D notices from every EDGAR filer through the daily form
/// index, and backfills their history newest day first. Runs in the worker process so it shares the
/// single SEC rate limiter with the other EDGAR scrapers; a capped cycle that leaves days unread
/// continues shortly after, yielding the shared budget in between.
/// </summary>
public class OfferingNoticeWorker : BaseScraperWorker
{
    // A cycle's EDGAR requests; with a short continuation gap the backlog drains in bursts.
    private const int DefaultMaxRequestsPerCycle = 500;

    // Linking reads every unlinked notice of a held CIK, so it runs hourly rather than every burst.
    private static readonly TimeSpan LinkInterval = TimeSpan.FromHours(1);

    private readonly IConfiguration _configuration;
    private DateTime _lastLinkedAtUtc = DateTime.MinValue;

    protected override string WorkerName => "Offering notice sweep";

    // A day's index is final from 06:00 Eastern the next morning; an hourly look finds it promptly.
    protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);
    protected override ErrorSource ErrorSource => ErrorSource.OfferingNoticeSweep;

    // Staggered past deploy, after the NPORT-P sweep, so the initial bursts do not collide.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(11);

    public OfferingNoticeWorker(
        ILogger<OfferingNoticeWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IConfiguration configuration
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _configuration = configuration;
    }

    protected override bool ValidateConfiguration()
    {
        if (!_configuration.GetValue("OfferingNotices:Enabled", true))
        {
            Logger.LogInformation("Offering notice sweep disabled (OfferingNotices:Enabled=false)");
            return false;
        }

        return ValidateSecContactEmail(_configuration, WorkerName, treatWhitespaceAsAbsent: true);
    }

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        var maxRequests = Math.Max(
            1,
            _configuration.GetValue(
                "OfferingNotices:MaxRequestsPerCycle",
                DefaultMaxRequestsPerCycle
            )
        );
        var backfill = _configuration.GetValue("OfferingNotices:BackfillEnabled", true);
        var utcNow = DateTime.UtcNow;
        var link = utcNow - _lastLinkedAtUtc >= LinkInterval;

        await using var scope = ScopeFactory.CreateAsyncScope();
        var sweep = scope.ServiceProvider.GetRequiredService<OfferingNoticeSweep>();
        var result = await sweep.Run(maxRequests, backfill, link, stoppingToken);
        if (link)
            _lastLinkedAtUtc = utcNow;

        Logger.LogInformation(
            "Offering notice sweep: {Stored} notices stored, {Linked} linked to held issuers{More}",
            result.Stored,
            result.Linked,
            result.MoreWorkQueued ? " (more queued)" : string.Empty
        );

        if (result.MoreWorkQueued)
            RequestImmediateContinuation();
    }
}
