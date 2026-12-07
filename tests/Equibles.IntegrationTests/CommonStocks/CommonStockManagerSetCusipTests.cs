using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Messaging.Contracts.CommonStocks;
using MassTransit;
using NSubstitute;

namespace Equibles.IntegrationTests.CommonStocks;

public class CommonStockManagerSetCusipTests
{
    private readonly EquityIdentityManager _sut;
    private readonly IBus _publishEndpoint = Substitute.For<IBus>();
    private readonly EquityIssuerRepository _repository;

    public CommonStockManagerSetCusipTests()
    {
        var context = TestDbContextFactory.Create(new CommonStocksModuleConfiguration());
        _repository = new EquityIssuerRepository(context);
        _sut = new EquityIdentityManager(_repository, _publishEndpoint);
    }

    private async Task<EquityIssuer> SeedStock(string cusip)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc",
            Cik: "0000320193",
            Cusip: cusip
        );
        _repository.Add(stock);
        await _repository.SaveChanges();
        return stock;
    }

    // Contract: a real CUSIP change publishes StockCusipChanged (so Holdings
    // can backfill 13F data sets processed while the stock was unresolvable)
    // and persists the new value.
    [Fact]
    public async Task SetCusip_CusipChanged_PublishesEventAndPersists()
    {
        EquityIssuer stock = await SeedStock(null);

        await _sut.SetCusip(stock, "037833100");

        stock.Presentation.Listing.Security.Cusip.Should().Be("037833100");
        await _publishEndpoint
            .Received(1)
            .Publish(
                Arg.Is<StockCusipChanged>(e =>
                    e.CommonStockId == stock.Id
                    && e.Ticker == "AAPL"
                    && e.PreviousCusip == null
                    && e.Cusip == "037833100"
                    && e.ChangedCusips.SequenceEqual(new[] { "037833100" })
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // The CUSIP it replaces stays an alias of the same security, so it is named beside the new
    // one: the importer stores both in one row, which the new CUSIP changes.
    [Fact]
    public async Task SetCusip_CusipReplaced_NamesTheNewCusipAndTheAliasOfItsListing()
    {
        EquityIssuer stock = await SeedStock("037833100");

        await _sut.SetCusip(stock, "594918104");

        await _publishEndpoint
            .Received(1)
            .Publish(
                Arg.Is<StockCusipChanged>(e =>
                    e.PreviousCusip == "037833100"
                    && e.ChangedCusips.SequenceEqual(new[] { "037833100", "594918104" })
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // Two issuers holding one CUSIP make it resolve to neither. Once this issuer moves on and
    // keeps it only as an alias, it resolves to the other issuer, whose missed positions are
    // filed under it.
    [Fact]
    public async Task SetCusip_CusipAnotherIssuerAlsoHolds_NamesItOnceItResolvesToThatIssuer()
    {
        EquityIssuer stock = await SeedStock("037833100");
        _repository.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "TWIN",
                Name: "Twin Inc",
                Cik: "0000999999",
                Cusip: "037833100"
            )
        );
        await _repository.SaveChanges();

        await _sut.SetCusip(stock, "594918104");

        await _publishEndpoint
            .Received(1)
            .Publish(
                Arg.Is<StockCusipChanged>(e => e.ChangedCusips.Contains("037833100")),
                Arg.Any<CancellationToken>()
            );
    }

    // No-op change must not publish (avoids spurious backfills / event noise).
    [Fact]
    public async Task SetCusip_SameCusip_DoesNotPublish()
    {
        EquityIssuer stock = await SeedStock("037833100");

        await _sut.SetCusip(stock, "037833100");

        await _publishEndpoint
            .DidNotReceive()
            .Publish(Arg.Any<StockCusipChanged>(), Arg.Any<CancellationToken>());
    }
}
