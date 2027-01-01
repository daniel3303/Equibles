using System.Data.Common;
using Equibles.Core.Calendars;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Finra.Data.Calendars;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Finra.HostedService;

public class FinraScraperWorker : BaseScraperWorker
{
    private readonly FinraScraperOptions _options;

    // True when the cycle just polled for a file FINRA hasn't published yet, so the next
    // wait uses the short poll interval rather than the idle wait-until-next-window. Reset
    // at the top of every DoWork, mirroring the base class resetting its own retry flag.
    private bool _pollWaitRequested;

    // The symbol starts and former symbols follow SEC cover pages and the stored daily rows, which
    // change at most daily; null until the first cycle of this process tries a refresh.
    private static readonly TimeSpan SymbolStartRefreshInterval = TimeSpan.FromHours(24);
    private DateTimeOffset? _symbolStartsRefreshedAt;

    private DateOnly? _companySymbolsCheckedOn;

    protected override string WorkerName => "FINRA scraper";
    protected override TimeSpan SleepInterval { get; }
    protected override ErrorSource ErrorSource => ErrorSource.FinraScraper;

    protected override TimeSpan NotReadyRetryInterval =>
        TimeSpan.FromMinutes(_options.ShortVolumePollIntervalMinutes);

    public FinraScraperWorker(
        ILogger<FinraScraperWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<FinraScraperOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _options = options.Value;
        SleepInterval = TimeSpan.FromHours(_options.SleepIntervalHours);
    }

    /// <summary>Current instant; a protected seam so tests can pin "now" deterministically.</summary>
    protected virtual DateTimeOffset UtcNow() => DateTimeOffset.UtcNow;

    protected override bool ValidateConfiguration()
    {
        using var scope = ScopeFactory.CreateScope();
        var finraClient = scope.ServiceProvider.GetRequiredService<IFinraClient>();
        if (!finraClient.IsConfigured)
        {
            Logger.LogWarning("FINRA Scraper stopped: FINRA API credentials not configured.");
            return false;
        }
        return true;
    }

    private static readonly TimeSpan EveningWindowLeadBuffer = TimeSpan.FromMinutes(15);

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        _pollWaitRequested = false;

        var etDate = EveningWindowDate();
        var inTradingEveningWindow = etDate != null && UsMarketCalendar.IsTradingDay(etDate.Value);
        if (inTradingEveningWindow)
            await EnsureLegacyPartitionsAdopted(stoppingToken);
        var shortVolumeOutstanding =
            inTradingEveningWindow && await ShortVolumeOutstanding(etDate.Value, stoppingToken);

        // On one of the ~24 publication evenings a year, the semi-monthly short-interest file is
        // what we are waiting for, so it is imported even while today's short-volume file is
        // still outstanding — otherwise a late daily file would starve the very import being
        // polled for. Checking the store BEFORE importing matters: once the settlement date has
        // landed the poll is satisfied, and short interest must drop back to its slow cadence
        // instead of re-running every minute until short volume catches up.
        var publishingCycle = PublishingCycleInWindow();
        var awaitingPublication =
            publishingCycle != null
            && !await SettlementDateStored(publishingCycle.SettlementDate, stoppingToken);

        if (shortVolumeOutstanding || awaitingPublication)
        {
            if (shortVolumeOutstanding)
            {
                await RunShortVolumeImportToday(stoppingToken);
                shortVolumeOutstanding = await ShortVolumeOutstanding(etDate.Value, stoppingToken);
            }

            if (awaitingPublication)
                await RunShortInterestImport(stoppingToken);

            var shortInterestOutstanding =
                awaitingPublication
                && !await SettlementDateStored(publishingCycle.SettlementDate, stoppingToken);

            if (shortVolumeOutstanding || shortInterestOutstanding)
            {
                Logger.LogInformation(
                    "FINRA has not published {Pending} yet; polling again in {Minutes} min",
                    PendingDescription(
                        shortVolumeOutstanding,
                        shortInterestOutstanding,
                        publishingCycle
                    ),
                    _options.ShortVolumePollIntervalMinutes
                );
                _pollWaitRequested = true;
                RequestRetrySoon();
                await RefreshListingSymbols(stoppingToken);
                // Keep evening minute-polling strictly isolated from historical backfill and
                // slow-cadence imports.
                return;
            }
        }

        await RunShortVolumeReconcileRecent(stoppingToken);
        if (!awaitingPublication)
            await RunShortInterestImport(stoppingToken);
        await RunOffExchangeVolumeImport(stoppingToken);
        // Before the symbol starts are refreshed, so the rows it lists are still there to list.
        await CheckCompanySymbols(stoppingToken);
        await RefreshListingSymbols(stoppingToken);
        // After the refresh, so the backfill reads the symbol starts and former symbols just recorded.
        await RunRetiredShortVolumeBackfill(stoppingToken);
        if (_options.DailyListEnabled)
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<FinraDailyListImportService>();
            await service.Import(stoppingToken);
        }

        await RunShortVolumeDrainOwed(stoppingToken);
    }

    // What the poll is still waiting on, for the log line. shortInterestOutstanding implies a
    // non-null cycle — it is only ever set from one.
    private static string PendingDescription(
        bool shortVolumeOutstanding,
        bool shortInterestOutstanding,
        ShortInterestReportingCycle publishingCycle
    )
    {
        var pending = new List<string>(2);
        if (shortVolumeOutstanding)
            pending.Add("today's short-volume file");
        if (shortInterestOutstanding)
            pending.Add($"short interest settling {publishingCycle.SettlementDate:yyyy-MM-dd}");
        return string.Join(" and ", pending);
    }

    // After the imports, so no refresh failure holds one back; the next cycle's imports read the new
    // starts and former symbols. The attempt is stamped first, so a refresh that keeps failing
    // retries daily, not every cycle, and a database failure keeps the recorded ones. Each refresh
    // fails alone, so one failing never skips the others.
    private async Task RefreshListingSymbols(CancellationToken stoppingToken)
    {
        var now = UtcNow();
        if (now - _symbolStartsRefreshedAt < SymbolStartRefreshInterval)
            return;

        _symbolStartsRefreshedAt = now;
        // Adopt any legacy partition markers before symbol-start or former-symbol refreshes can
        // write coverage rows.
        await EnsureLegacyPartitionsAdopted(stoppingToken);
        // First, so a fund's rows that belong to a known earlier company move there before the symbol
        // starts could withdraw them.
        await RefreshAlone(
            "fund symbol starts",
            "FundSymbolStarts.Refresh",
            async services =>
            {
                var service = services.GetRequiredService<ReusedFundSymbolService>();
                var count = await service.Refresh(stoppingToken);
                Logger.LogInformation("{Count} fund listings carry a recorded start", count);
            }
        );
        await RefreshAlone(
            "listing symbol starts",
            "SymbolStarts.Refresh",
            async services =>
            {
                var service = services.GetRequiredService<ListingSymbolStartService>();
                var count = await service.Refresh(stoppingToken);
                Logger.LogInformation("{Count} listings carry a recorded symbol start", count);
            }
        );
        await RefreshAlone(
            "listing former symbols",
            "FormerSymbols.Refresh",
            async services =>
            {
                var service = services.GetRequiredService<ListingFormerSymbolService>();
                var count = await service.Refresh(stoppingToken);
                Logger.LogInformation("{Count} former symbol spans recorded", count);
            }
        );
    }

    // Once a day, and never while polling for a file: it reads the rows of every listing with a reused
    // symbol. The service keeps other workers and a restarted one to the same check.
    private async Task CheckCompanySymbols(CancellationToken stoppingToken)
    {
        var day = DateOnly.FromDateTime(UtcNow().UtcDateTime);
        if (_companySymbolsCheckedOn == day)
            return;

        _companySymbolsCheckedOn = day;
        // It can write coverage rows, so any legacy partition markers are adopted before it.
        await EnsureLegacyPartitionsAdopted(stoppingToken);
        await RefreshAlone(
            "company symbol starts",
            "CompanySymbolStarts.Refresh",
            services =>
                services.GetRequiredService<ReusedCompanySymbolService>().CheckDaily(stoppingToken)
        );
    }

    private async Task RefreshAlone(
        string refreshed,
        string context,
        Func<IServiceProvider, Task> refresh
    )
    {
        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            await refresh(scope.ServiceProvider);
        }
        catch (Exception ex)
            when (ex
                    is DbException
                        or DbUpdateException
                        or InvalidOperationException
                        or TimeoutException
            )
        {
            Logger.LogError(
                ex,
                "Refreshing {Refreshed} failed; keeping the recorded ones",
                refreshed
            );
            await ErrorReporter.Report(ErrorSource, context, ex);
        }
    }

    private async Task EnsureLegacyPartitionsAdopted(CancellationToken stoppingToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var shortVolume = scope.ServiceProvider.GetService<ShortVolumeImportService>();
        if (shortVolume != null)
            await shortVolume.EnsureAdoptedIfLegacyExists(stoppingToken);
        var offExchange = scope.ServiceProvider.GetService<OffExchangeVolumeImportService>();
        if (offExchange != null)
            await offExchange.EnsureAdoptedIfLegacyExists(stoppingToken);
    }

    private async Task RunShortVolumeImportToday(CancellationToken stoppingToken)
    {
        Logger.LogInformation("Polling today's daily short volume file");
        await using var scope = ScopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ShortVolumeImportService>();
        await service.ImportToday(stoppingToken);
    }

    private async Task RunShortVolumeReconcileRecent(CancellationToken stoppingToken)
    {
        Logger.LogInformation("Starting recent daily short volume reconciliation");
        await using var scope = ScopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ShortVolumeImportService>();
        await service.ReconcileRecent(stoppingToken);
    }

    private async Task RunShortVolumeDrainOwed(CancellationToken stoppingToken)
    {
        DateTimeOffset? stopBeforeUtc = null;
        if (_options.EveningPollEnabled)
        {
            var now = UtcNow();
            var untilWindow = UsMarketCalendar.TimeUntilNextWindowStart(
                now,
                TimeSpan.FromHours(_options.WindowStartHourEt)
            );
            stopBeforeUtc = now + untilWindow - EveningWindowLeadBuffer;
        }

        Logger.LogInformation("Starting daily short volume owed backfill drain");
        await using var scope = ScopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ShortVolumeImportService>();
        await service.DrainOwed(stoppingToken, stopBeforeUtc);
    }

    private async Task RunShortInterestImport(CancellationToken stoppingToken)
    {
        Logger.LogInformation("Starting short interest import");
        await using var scope = ScopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ShortInterestImportService>();
        await service.Import(stoppingToken);
    }

    private async Task RunOffExchangeVolumeImport(CancellationToken stoppingToken)
    {
        Logger.LogInformation("Starting off-exchange volume import");
        await using var scope = ScopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<OffExchangeVolumeImportService>();
        await service.Import(stoppingToken);
    }

    // History only, so a failure is reported and the rest of the cycle goes on.
    private async Task RunRetiredShortVolumeBackfill(CancellationToken stoppingToken)
    {
        if (!_options.RetiredShortVolumeBackfillEnabled)
            return;

        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var service =
                scope.ServiceProvider.GetRequiredService<RetiredShortVolumeImportService>();
            await service.Import(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Backfilling the short volume of retired listings failed");
            await ErrorReporter.Report(ErrorSource, "RetiredShortVolume.Import", ex);
        }
    }

    // True while today's exact scope partition marker is still missing during the post-close
    // trading-day window.
    private async Task<bool> ShortVolumeOutstanding(
        DateOnly etDate,
        CancellationToken stoppingToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ShortVolumeImportService>();
        var completed = await service.IsDateCompleted(etDate, stoppingToken);
        return !completed;
    }

    // The short-interest cycle FINRA publishes today, when ET-now is inside the post-close
    // window and the publication poll is enabled; null on any other cycle. Publication dates
    // are derived as trading-day arithmetic, so they are always trading days.
    private ShortInterestReportingCycle PublishingCycleInWindow()
    {
        if (!_options.ShortInterestPublicationPollEnabled)
            return null;

        var etDate = EveningWindowDate();
        return etDate == null ? null : ShortInterestCalendar.PublishingOn(etDate.Value);
    }

    // Today's ET date when evening polling is enabled and ET-now is inside the post-close
    // window; null otherwise. The window opens at the regular market close so a file that
    // lands minutes later is picked up the same evening.
    private DateOnly? EveningWindowDate()
    {
        if (!_options.EveningPollEnabled)
            return null;

        var nowEt = UsMarketCalendar.ToEastern(UtcNow());
        var timeOfDay = nowEt.TimeOfDay;
        if (
            timeOfDay < TimeSpan.FromHours(_options.WindowStartHourEt)
            || timeOfDay >= TimeSpan.FromHours(_options.WindowEndHourEt)
        )
            return null;

        return DateOnly.FromDateTime(nowEt.DateTime);
    }

    // True once any row for this settlement date has landed — the importer stores nothing for
    // a date FINRA has not published, so the first stored row means the file is out.
    private async Task<bool> SettlementDateStored(
        DateOnly settlementDate,
        CancellationToken stoppingToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<ShortInterestRepository>();
        return await repo.GetBySettlementDate(settlementDate).AnyAsync(stoppingToken);
    }

    protected override Task WaitForNextCycle(TimeSpan interval, CancellationToken stoppingToken) =>
        base.WaitForNextCycle(EffectiveWait(interval), stoppingToken);

    // The wait the worker actually uses. While polling, the short retry interval passes
    // through unchanged. On an idle cycle (and only when evening polling is enabled) it is
    // capped at the time until the next trading-day poll window, so a long SleepInterval
    // never sleeps past the evening the file publishes. Protected so tests can pin it.
    protected TimeSpan EffectiveWait(TimeSpan interval)
    {
        if (_pollWaitRequested || !_options.EveningPollEnabled)
            return interval;

        var untilWindow = UsMarketCalendar.TimeUntilNextWindowStart(
            UtcNow(),
            TimeSpan.FromHours(_options.WindowStartHourEt)
        );
        return untilWindow < interval ? untilWindow : interval;
    }
}
