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
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.InsiderTrading.Data;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data;
using Equibles.Prices.Data;
using Equibles.Prices.Repositories;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Web.Services;

namespace Equibles.IntegrationTests.Web;

/// <summary>
/// Pins LoadHoldingsCombinedTab's data-present path (only the fewer-than-two-
/// quarters unavailable path was covered): with two quarters it must mark the
/// combined view available and assemble one row per holder — the latest filing
/// for holders who refiled, the prior-quarter fallback for those who didn't.
/// </summary>
public class StockTabServiceLoadHoldingsCombinedTabTwoQuartersTests : IDisposable
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly StockTabService _sut;

    public StockTabServiceLoadHoldingsCombinedTabTwoQuartersTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new MediaModuleConfiguration(),
            new SecTestModuleConfiguration(),
            new FinancialFactsModuleConfiguration(),
            new FinraModuleConfiguration(),
            new HoldingsModuleConfiguration(),
            new CorporateActionsModuleConfiguration(),
            new InsiderTradingModuleConfiguration(),
            new CongressModuleConfiguration(),
            new PricesModuleConfiguration()
        );

        _sut = new StockTabService(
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
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task LoadHoldingsCombinedTab_TwoQuarters_TakesLatestPositionPerHolder()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        _dbContext.Set<EquityIssuer>().Add(stock);
        Equibles.TestSupport.NativeListingSeed.ForStock(_dbContext, stock);

        var refiled = new InstitutionalHolder
        {
            Id = Guid.NewGuid(),
            Name = "Refiled",
            Cik = "1",
        };
        var newFiler = new InstitutionalHolder
        {
            Id = Guid.NewGuid(),
            Name = "NewFiler",
            Cik = "2",
        };
        var droppedOff = new InstitutionalHolder
        {
            Id = Guid.NewGuid(),
            Name = "Dropped",
            Cik = "3",
        };
        _dbContext.Set<InstitutionalHolder>().AddRange(refiled, newFiler, droppedOff);

        var prior = new DateOnly(2024, 9, 30);
        var current = new DateOnly(2024, 12, 31);
        // refiled: both quarters -> combined keeps the current (150) row, not the prior.
        _dbContext
            .Set<InstitutionalHolding>()
            .Add(Make(stock.Id, refiled.Id, prior, 100, 1_000_000));
        _dbContext
            .Set<InstitutionalHolding>()
            .Add(Make(stock.Id, refiled.Id, current, 150, 1_500_000));
        // newFiler: current only.
        _dbContext
            .Set<InstitutionalHolding>()
            .Add(Make(stock.Id, newFiler.Id, current, 50, 500_000));
        // droppedOff: prior only -> combined falls back to the prior (80) row.
        _dbContext
            .Set<InstitutionalHolding>()
            .Add(Make(stock.Id, droppedOff.Id, prior, 80, 800_000));
        // Option rows, one filed now and one carried: neither adds shares or value.
        var filedPut = Make(stock.Id, newFiler.Id, current, 7_000, 70_000_000);
        filedPut.OptionType = OptionType.Put;
        var carriedPut = Make(stock.Id, droppedOff.Id, prior, 9_000, 90_000_000);
        carriedPut.OptionType = OptionType.Put;
        _dbContext.Set<InstitutionalHolding>().AddRange(filedPut, carriedPut);
        await _dbContext.SaveChangesAsync();

        var result = await _sut.LoadHoldingsCombinedTab(stock);

        result.TotalValue.Should().Be(1_500_000 + 500_000 + 800_000);
        result.IsCombinedView.Should().BeTrue();
        result.IsCombinedAvailable.Should().BeTrue("two quarters exist");
        result.HolderCount.Should().Be(3); // one row per distinct holder
        result.TotalShares.Should().Be(280); // 150 (current) + 50 (current) + 80 (prior fallback)
    }

    private static InstitutionalHolding Make(
        Guid stockId,
        Guid holderId,
        DateOnly reportDate,
        long shares,
        long value
    ) =>
        new()
        {
            EquityIssuerId = stockId,
            InstitutionalHolderId = holderId,
            ReportDate = reportDate,
            FilingDate = reportDate.AddDays(45),
            Shares = shares,
            Value = value,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber =
                $"acc-{stockId:N}".Substring(0, 12)
                + $"-{holderId:N}".Substring(0, 8)
                + $"-{reportDate:yyyyMMdd}",
        };
}
