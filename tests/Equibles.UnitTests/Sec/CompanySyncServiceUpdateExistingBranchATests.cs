using System.Reflection;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.HostedService.Services;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins <c>UpdateExistingStock</c>'s obsolete-holder-removal arm (Branch A) —
/// reachable only when the ticker an existing CIK now wants is held by a stock
/// whose own CIK dropped out of the SEC feed. Driven directly via reflection
/// with a fully-constructed <c>StockSyncState</c> so there is no
/// orchestration role-mapping ambiguity (the path the prior orchestration
/// attempts couldn't reach deterministically).
/// </summary>
public class CompanySyncServiceUpdateExistingBranchATests
{
    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private static CompanySyncService BuildSut() =>
        new(
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ISecEdgarClient>(),
            Options.Create(new WorkerOptions()),
            Substitute.For<ILogger<CompanySyncService>>(),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Substitute.For<IBus>()
        );

    private static object BuildState(
        EquiblesFinancialDbContext db,
        EquityIssuer existingStock,
        EquityIssuer tickerHolder,
        string primaryTicker
    )
    {
        var t = typeof(CompanySyncService).GetNestedType("StockSyncState", BindingFlags.NonPublic);
        var s = Activator.CreateInstance(t);
        void Set(string n, object v) => t.GetProperty(n).SetValue(s, v);
        // existingStock is in the feed; tickerHolder's CIK is NOT in SecCiks.
        Set("SecCiks", new HashSet<string> { existingStock.Cik });
        Set("ExistingStocks", new List<EquityIssuer> { existingStock });
        Set("ExistingCiks", new HashSet<string> { existingStock.Cik });
        Set(
            "ExistingPrimaryTickers",
            new HashSet<string> { existingStock.Presentation.Listing.Ticker, primaryTicker }
        );
        Set(
            "PrimaryTickerToStock",
            new Dictionary<string, EquityIssuer> { [primaryTicker] = tickerHolder }
        );
        Set("SecondaryCikToParent", new Dictionary<string, EquityIssuer>());
        Set("CommonStockRepository", new EquityIssuerRepository(db));
        Set(
            "CommonStockManager",
            new EquityIdentityManager(new EquityIssuerRepository(db), Substitute.For<IBus>())
        );
        Set("DbContext", db);
        return s;
    }

    private static Task Invoke(
        CompanySyncService sut,
        CompanyInfo secCompany,
        string primaryTicker,
        object state
    )
    {
        var m = typeof(CompanySyncService).GetMethod(
            "UpdateExistingStock",
            BindingFlags.NonPublic | BindingFlags.Instance
        );
        return (Task)m.Invoke(sut, [secCompany, primaryTicker, new List<string>(), state]);
    }

    [Fact]
    public async Task UpdateExistingStock_TickerHeldByOutOfFeedStock_RetiresHolderThenUpdates()
    {
        using var db = NewDb();
        EquityIssuer existing = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000002",
            Ticker: "OLD",
            Name: "Old Name"
        );
        EquityIssuer obsolete = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "NEWT",
            Name: "Obsolete Holder"
        );
        db.Set<EquityIssuer>().AddRange(existing, obsolete);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Re-read the tracked instances the state will hand to the service.
        EquityIssuer existingTracked = await new EquityIssuerRepository(db)
            .GetAll()
            .FirstAsync(s => s.Cik == "0000000002");
        EquityIssuer obsoleteTracked = await new EquityIssuerRepository(db)
            .GetAll()
            .FirstAsync(s => s.Cik == "0000000999");
        var state = BuildState(db, existingTracked, obsoleteTracked, "NEWT");
        var secCompany = new CompanyInfo
        {
            Cik = "0000000002",
            Name = "Updated Name",
            Tickers = ["NEWT"],
        };

        await Invoke(BuildSut(), secCompany, "NEWT", state);

        EquityIssuer retired = await new EquityIssuerRepository(db)
            .GetAll()
            .FirstAsync(s => s.Cik == "0000000999");
        retired
            .Presentation.Listing.Active.Should()
            .BeFalse("the historical identity must remain without a live claim");
        EquityIssuer updated = await new EquityIssuerRepository(db)
            .GetAll()
            .FirstAsync(s => s.Cik == "0000000002");
        updated.Presentation.Listing.Ticker.Should().Be("NEWT");
        updated.Name.Should().Be("Updated Name");
        updated.NameAliases.Should().Contain("Old Name");
    }

    [Fact]
    public async Task UpdateExistingStock_ObsoleteDeleteFails_LogsReportsAndReturns()
    {
        var db = NewDb();
        EquityIssuer existing = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000002",
            Ticker: "OLD",
            Name: "Old Name"
        );
        EquityIssuer obsolete = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "NEWT",
            Name: "Obsolete Holder"
        );
        db.Set<EquityIssuer>().AddRange(existing, obsolete);
        await db.SaveChangesAsync();
        var state = BuildState(db, existing, obsolete, "NEWT");
        var secCompany = new CompanyInfo
        {
            Cik = "0000000002",
            Name = "Updated Name",
            Tickers = ["NEWT"],
        };

        // Dispose the context so the obsolete-holder SaveChanges throws,
        // exercising Branch A's catch (log + report + early return).
        db.Dispose();

        await Invoke(BuildSut(), secCompany, "NEWT", state);

        existing
            .Presentation.Listing.Ticker.Should()
            .Be("OLD", "Branch A returned before the main update ran");
    }

    // A home listing stands in for a silent US line until that line trades again; SEC's list says nothing about trading, so
    // neither an unchanged row, a renamed company nor a new US symbol hands the company back.
    [Theory]
    [InlineData("ABCDF", "Home Listed Corp")]
    [InlineData("ABCDF", "Renamed Corp")]
    [InlineData("ABCXF", "Home Listed Corp")]
    public async Task UpdateExistingStock_HomeListingStandsInForTheUsLine_KeepsThePresentation(
        string secTicker,
        string secName
    )
    {
        using var db = NewDb();
        EquityIssuer moved = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000002",
            Ticker: "ABCDF",
            Name: "Home Listed Corp"
        );
        var home = new EquityListing
        {
            Ticker = "ABCD",
            MarketCountryCode = "CA",
            MarketIdentifierCode = "XTSE",
            IdentityState = EquityIdentityState.Verified,
            IsDirectoryListed = true,
        };
        moved.Securities.Add(new EquitySecurity { Issuer = moved, Listings = [home] });
        moved.Presentation.PreviousListing = moved.Presentation.Listing;
        moved.Presentation.Listing = home;
        EquityIssuer other = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000999",
            Ticker: "OTHER",
            Name: "Other"
        );
        db.Set<EquityIssuer>().AddRange(moved, other);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var repository = new EquityIssuerRepository(db);
        var state = BuildState(
            db,
            await repository.GetAll().FirstAsync(s => s.Cik == "0000000002"),
            await repository.GetAll().FirstAsync(s => s.Cik == "0000000999"),
            "OTHER"
        );

        await Invoke(
            BuildSut(),
            new CompanyInfo
            {
                Cik = "0000000002",
                Name = secName,
                Tickers = [secTicker],
            },
            secTicker,
            state
        );

        db.ChangeTracker.Clear();
        var stored = await repository.GetAll().FirstAsync(s => s.Cik == "0000000002");
        stored.Presentation.Listing.Ticker.Should().Be("ABCD");
        stored.Name.Should().Be(secName);
        var main = UsEquityDirectory.MainLine(stored);
        main.Ticker.Should().Be(secTicker);
        main.Active.Should().BeTrue();
        main.IsDirectoryListed.Should().BeTrue();
        (await repository.GetUsByTicker(secTicker)).Id.Should().Be(moved.Id);
    }
}
