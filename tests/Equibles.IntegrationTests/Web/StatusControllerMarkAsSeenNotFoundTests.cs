using Equibles.Cboe.Data;
using Equibles.Cboe.Repositories;
using Equibles.Cftc.Data;
using Equibles.Cftc.Repositories;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Data;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Finra.Data;
using Equibles.Finra.Repositories;
using Equibles.Fred.Data;
using Equibles.Fred.Repositories;
using Equibles.Holdings.Data;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data;
using Equibles.Messaging;
using Equibles.Prices.Data;
using Equibles.Prices.Repositories;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.Web.Controllers;
using Equibles.Web.FlashMessage.Contracts;
using Equibles.Web.Services;
using Equibles.Web.Services.Activity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Web;

/// <summary>
/// Sibling to StatusControllerShowNotFoundTests. The Show / MarkAsSeen / Delete
/// actions all share the same not-found-redirect pattern (Show is pinned).
/// MarkAsSeen specifically must NOT proceed to call ErrorManager.MarkAsSeen
/// with a null error — a refactor that dropped the null guard would NRE the
/// moment an operator double-clicked the "Mark as seen" button (concurrent
/// requests can race the delete-or-purge worker). Pin the redirect-without-
/// mark contract.
/// </summary>
public class StatusControllerMarkAsSeenNotFoundTests : IDisposable
{
    private readonly Equibles.Data.EquiblesFinancialDbContext _dbContext;

    public StatusControllerMarkAsSeenNotFoundTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new MediaModuleConfiguration(),
            new SecTestModuleConfiguration(),
            new HoldingsModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new FinraModuleConfiguration(),
            new InsiderTradingModuleConfiguration(),
            new CongressModuleConfiguration(),
            new FredModuleConfiguration(),
            new PricesModuleConfiguration(),
            new ErrorsModuleConfiguration(),
            new CftcModuleConfiguration(),
            new CboeModuleConfiguration()
        );
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task MarkAsSeen_NonExistentErrorId_FlashesErrorAndRedirectsWithoutCallingManager()
    {
        var flashMessage = Substitute.For<IFlashMessage>();
        var errorRepository = new ErrorRepository(_dbContext);
        var errorManager = Substitute.ForPartsOf<ErrorManager>(errorRepository);
        var dataCountService = new DataCountService(
            new EquityIssuerRepository(_dbContext),
            new DocumentRepository(_dbContext),
            new InsiderTransactionRepository(_dbContext),
            new CongressionalTradeRepository(_dbContext),
            new InstitutionalHoldingRepository(_dbContext),
            new FailToDeliverRepository(_dbContext),
            new FredObservationRepository(_dbContext),
            new EquityDailyStockPriceRepository(_dbContext),
            new CftcPositionReportRepository(_dbContext),
            new CboePutCallRatioRepository(_dbContext),
            new CboeVixDailyRepository(_dbContext)
        );
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>())
            .Build();

        var controller = new StatusController(
            errorRepository,
            errorManager,
            flashMessage,
            configuration,
            _dbContext,
            new StatusCountService(
                _dbContext,
                dataCountService,
                errorRepository,
                Substitute.For<ILogger<StatusCountService>>()
            ),
            new ActivityFeedBroadcaster(),
            Microsoft.Extensions.Options.Options.Create(
                new Equibles.Integrations.EquiblesApi.Configuration.EquiblesApiOptions
                {
                    ApiKey = "eq_test",
                }
            ),
            null,
            Substitute.For<ILogger<StatusController>>()
        );
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext(),
        };
        controller.TempData = Substitute.For<ITempDataDictionary>();

        var result = await controller.MarkAsSeen(Guid.NewGuid());

        var redirect = result.Should().BeOfType<RedirectToActionResult>().Subject;
        redirect.ActionName.Should().Be(nameof(StatusController.Index));
        flashMessage.Received(1).Error("Error not found.");
    }
}
