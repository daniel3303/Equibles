using Equibles.Errors.BusinessLogic;
using Equibles.Sec.HostedService.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Reads every Form D and D/A on EDGAR, from private filers as well as held issuers, live and back
/// to September 2008, and completes the filer CIK and file number of notices the issuer feed stored.
/// </summary>
public class FormDMarketWideWorker : MarketWideOfferingWorker<FormDMarketWideLane>
{
    public FormDMarketWideWorker(
        ILogger<FormDMarketWideWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IConfiguration configuration
    )
        : base(logger, scopeFactory, errorReporter, configuration) { }

    protected override string WorkerName => "Form D market-wide";

    protected override int DocumentsPerCycle => 400;

    // Staggered past the other SEC lanes' startup bursts.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(13);
}
