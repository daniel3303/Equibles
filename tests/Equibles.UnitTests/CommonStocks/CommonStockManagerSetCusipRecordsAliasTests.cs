using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Equibles.UnitTests.CommonStocks;

// SetCusip's alias contract: replacing a non-null CUSIP records the retired
// value as a CommonStockCusipAlias so import-time resolution keeps mapping it
// to the stock (laggard 13F filers and historical data sets reference the old
// CUSIP long after the change). First-time seeding (null → value) retires
// nothing, so it must record nothing; and a CUSIP already present in the alias
// table must not be added twice (the unique index would abort the save).
public class CommonStockManagerSetCusipRecordsAliasTests
{
    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );
    }

    private static async Task<(
        EquityIdentityManager Sut,
        EquiblesFinancialDbContext Db,
        EquityIssuer Stock
    )> Arrange(string initialCusip)
    {
        var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BBUC",
            Name: "Brookfield Business Corp",
            Cik: "1654795",
            Cusip: initialCusip
        );
        db.Set<EquityIssuer>().Add(stock);
        await db.SaveChangesAsync();

        EquityIdentityManager sut = new EquityIdentityManager(
            new EquityIssuerRepository(db),
            Substitute.For<IBus>()
        );
        return (sut, db, stock);
    }

    [Fact]
    public async Task SetCusip_ReplacingExistingCusip_RecordsRetiredCusipAsAlias()
    {
        var (sut, db, stock) = await Arrange("11259V106");

        await sut.SetCusip(stock, "113006100");

        stock.Presentation.Listing.Security.Cusip.Should().Be("113006100");
        var alias = await db.Set<EquityIssuerCusipAlias>().SingleAsync();
        alias.Cusip.Should().Be("11259V106");
        alias.EquityIssuerId.Should().Be(stock.Id);
    }

    // The number belonged to the silent US line, not to the home listing that presents the company.
    [Fact]
    public async Task SetCusip_OnAHomePresentedCompany_RecordsTheAliasOnTheUsSecurity()
    {
        var (sut, db, stock) = await Arrange("11259V106");
        Equibles.TestSupport.EquityIssuerSeed.PresentAtHome(stock, "BBU");
        await db.SaveChangesAsync();

        await sut.SetCusip(stock, "113006100");

        var alias = await db.Set<EquityIssuerCusipAlias>().SingleAsync();
        alias.Cusip.Should().Be("11259V106");
        alias
            .EquitySecurityId.Should()
            .Be(stock.Presentation.PreviousListing.EquitySecurityId)
            .And.NotBe(stock.Presentation.Listing.EquitySecurityId);
    }

    [Fact]
    public async Task SetCusip_FirstTimeSeedingFromNull_RecordsNoAlias()
    {
        var (sut, db, stock) = await Arrange(null);

        await sut.SetCusip(stock, "113006100");

        stock.Presentation.Listing.Security.Cusip.Should().Be("113006100");
        (await db.Set<EquityIssuerCusipAlias>().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task SetCusip_RetiredCusipAlreadyAliased_DoesNotDuplicateAliasRow()
    {
        var (sut, db, stock) = await Arrange("11259V106");
        db.Set<EquityIssuerCusipAlias>()
            .Add(new EquityIssuerCusipAlias { EquityIssuerId = stock.Id, Cusip = "11259V106" });
        await db.SaveChangesAsync();

        await sut.SetCusip(stock, "113006100");

        stock.Presentation.Listing.Security.Cusip.Should().Be("113006100");
        var aliases = await db.Set<EquityIssuerCusipAlias>().ToListAsync();
        aliases.Should().ContainSingle().Which.Cusip.Should().Be("11259V106");
    }
}
