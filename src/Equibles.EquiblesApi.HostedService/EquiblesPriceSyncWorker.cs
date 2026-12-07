using Equibles.EquiblesApi.HostedService.Configuration;
using Equibles.EquiblesApi.HostedService.Services;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Worker;
using Microsoft.Extensions.Options;

namespace Equibles.EquiblesApi.HostedService;

public class EquiblesPriceSyncWorker : BaseScraperWorker
{
    protected override string WorkerName => "Equibles price sync";
    private readonly TimeSpan _sleepInterval;

    protected override TimeSpan SleepInterval => _sleepInterval;
    protected override ErrorSource ErrorSource => ErrorSource.EquiblesPriceSync;

    public EquiblesPriceSyncWorker(
        ILogger<EquiblesPriceSyncWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<EquiblesPriceSyncOptions> options
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _sleepInterval = TimeSpan.FromHours(Math.Max(1, options.Value.SleepIntervalHours));
    }

    protected override Task DoWork(CancellationToken stoppingToken) =>
        RunImport<EquiblesPriceSyncService>(stoppingToken);
}
