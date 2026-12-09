using Equibles.Errors.BusinessLogic;
using Equibles.Sec.HostedService.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.HostedService;

/// <summary>
/// Reads every Regulation Crowdfunding notice on EDGAR (Form C, C/A, C-U, C-AR, C-TR, C-W and their
/// amendments) into crowdfunding offerings, live and back to May 2016.
/// </summary>
public class CrowdfundingOfferingWorker : MarketWideOfferingWorker<CrowdfundingOfferingLane>
{
    public CrowdfundingOfferingWorker(
        ILogger<CrowdfundingOfferingWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IConfiguration configuration
    )
        : base(logger, scopeFactory, errorReporter, configuration) { }

    protected override string WorkerName => "Crowdfunding offerings";

    // Each notice costs two requests (document and header).
    protected override int DocumentsPerCycle => 200;

    // Staggered past the other SEC lanes' startup bursts.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(11);
}
