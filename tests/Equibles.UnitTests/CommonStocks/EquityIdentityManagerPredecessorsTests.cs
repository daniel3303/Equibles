using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Messaging.Contracts.CommonStocks;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.UnitTests.CommonStocks;

public class EquityIdentityManagerPredecessorsTests
{
    private const string OldCusip = "000001100";
    private const string MainCusip = "000002100";

    private static EquiblesFinancialDbContext NewDb() =>
        new(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );

    [Fact]
    public async Task ConvertProvenPredecessors_RetiredSecurityHasOnlyActiveSecondLine_Converts()
    {
        using var db = NewDb();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "NEW",
            Name: "Renamed Company",
            Cusip: MainCusip
        );
        var retired = UsEquityDirectory.GetOrAddListing(issuer, "OLD");
        retired.Active = false;
        retired.Security.Cusip = OldCusip;
        retired.Security.Isin = $"US{OldCusip}5";
        retired.Security.Listings.Add(
            new EquityListing
            {
                Security = retired.Security,
                EquitySecurityId = retired.EquitySecurityId,
                Ticker = "OLD2",
                MarketIdentifierCode = "XETR",
                MarketCountryCode = "DE",
                Active = true,
                IsDirectoryListed = true,
                IsSecondLine = true,
            }
        );
        db.Add(issuer);
        await db.SaveChangesAsync();
        var bus = Substitute.For<IBus>();
        var sut = new EquityIdentityManager(new EquityIssuerRepository(db), bus);

        var result = await sut.ConvertProvenPredecessors(
            issuer.Id,
            CusipHandoverRule.Version,
            _ => Task.FromResult<IReadOnlyList<ProvenPredecessor>>([Predecessor()])
        );

        result.Should().Be(PredecessorConversionResult.Converted);
        retired.Security.Cusip.Should().BeNull();
        retired.Security.Isin.Should().BeNull();
        (await db.Set<EquityIssuerCusipAlias>().SingleAsync()).Cusip.Should().Be(OldCusip);
        await bus.Received(1).Publish(Arg.Any<StockCusipChanged>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConvertProvenPredecessors_RetiredSecurityHasActivePrimaryListing_ReturnsStillTrading()
    {
        using var db = NewDb();
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0001000001",
            Ticker: "NEW",
            Name: "Renamed Company",
            Cusip: MainCusip
        );
        var retired = UsEquityDirectory.GetOrAddListing(issuer, "OLD");
        retired.Active = true;
        retired.IsSecondLine = false;
        retired.Security.Cusip = OldCusip;
        retired.Security.Isin = $"US{OldCusip}5";
        db.Add(issuer);
        await db.SaveChangesAsync();
        var bus = Substitute.For<IBus>();
        var sut = new EquityIdentityManager(new EquityIssuerRepository(db), bus);

        var result = await sut.ConvertProvenPredecessors(
            issuer.Id,
            CusipHandoverRule.Version,
            _ => Task.FromResult<IReadOnlyList<ProvenPredecessor>>([Predecessor()])
        );

        result.Should().Be(PredecessorConversionResult.StillTrading);
        retired.Security.Cusip.Should().Be(OldCusip);
        retired.Security.Isin.Should().Be($"US{OldCusip}5");
        (await db.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
        await bus.DidNotReceive()
            .Publish(Arg.Any<StockCusipChanged>(), Arg.Any<CancellationToken>());
    }

    private static ProvenPredecessor Predecessor() =>
        new(
            "OLD",
            OldCusip,
            new DateOnly(2018, 1, 2),
            new DateOnly(2019, 12, 31),
            CusipHandoverProof.OwnRecord,
            null,
            MainCusip
        );
}
