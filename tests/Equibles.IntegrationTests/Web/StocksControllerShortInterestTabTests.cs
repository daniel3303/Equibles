using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Data;
using Equibles.Congress.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.Data;
using Equibles.Finra.Data;
using Equibles.Finra.Repositories;
using Equibles.Holdings.Data;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Media.Data;
using Equibles.Prices.Data;
using Equibles.Prices.Repositories;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Web.Controllers;
using Equibles.Web.Services;
using Equibles.Web.ViewModels.Stocks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.IntegrationTests.Web;

/// <summary>
/// Continues the per-tab StocksController pins (Holdings, CongressionalTrades,
/// InsiderTrading, Documents, ShortVolume already landed). This pins
/// <c>ShortInterest</c>: an existing ticker resolves, renders the shared "Show"
/// view with <c>ActiveTab == "short-interest"</c>, and stashes a
/// <see cref="ShortInterestTabViewModel"/> in <c>ViewData["TabViewModel"]</c>.
/// The tab actions are copy-paste shaped; a wrong slug or view name pasted here
/// is invisible to every other test.
/// </summary>
public class StocksControllerShortInterestTabTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;

    public StocksControllerShortInterestTabTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new MediaModuleConfiguration(),
            new SecTestModuleConfiguration(),
            new FinancialFactsModuleConfiguration(),
            new HoldingsModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new FinraModuleConfiguration(),
            new InsiderTradingModuleConfiguration(),
            new CongressModuleConfiguration(),
            new PricesModuleConfiguration()
        );
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task ShortInterest_ExistingTicker_ReturnsShowViewWithShortInterestTab()
    {
        _dbContext
            .Set<EquityIssuer>()
            .Add(Equibles.TestSupport.EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple Inc."));
        await _dbContext.SaveChangesAsync();

        var stockTabService = new StockTabService(
            new InstitutionalHoldingRepository(_dbContext),
            new InstitutionalHolderRepository(_dbContext),
            new DailyShortVolumeRepository(_dbContext),
            new ShortInterestRepository(_dbContext),
            new FailToDeliverRepository(_dbContext),
            new DocumentRepository(_dbContext),
            new InsiderTransactionRepository(_dbContext),
            new Form144FilingRepository(_dbContext),
            new FormDFilingRepository(_dbContext),
            new NCenFilingRepository(_dbContext),
            new NportFilingRepository(_dbContext),
            new CongressionalTradeRepository(_dbContext),
            new EquityDailyStockPriceRepository(_dbContext),
            new FinancialFactRepository(_dbContext),
            new FinancialConceptRepository(_dbContext),
            new EquityIssuerRepository(_dbContext)
        );
        var controller = new StocksController(
            new EquityIssuerRepository(_dbContext),
            new InstitutionalHolderRepository(_dbContext),
            new InstitutionalHoldingRepository(_dbContext),
            new DocumentRepository(_dbContext),
            stockTabService,
            Substitute.For<IFileManager>(),
            Substitute.For<ILogger<StocksController>>()
        )
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var result = await controller.ShortInterest("aapl");

        var view = result.Should().BeOfType<ViewResult>().Subject;
        view.ViewName.Should().Be("Show");
        var model = view.Model.Should().BeOfType<StockDetailViewModel>().Subject;
        model.ActiveTab.Should().Be("short-interest");
        controller.ViewData["TabViewModel"].Should().BeOfType<ShortInterestTabViewModel>();
    }
}
