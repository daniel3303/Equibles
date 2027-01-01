using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NSubstitute;

namespace Equibles.UnitTests.CommonStocks;

/// <summary>
/// Covers the non-relational fallback of <see cref="EquityIssuerRepository.GetUsByTickers"/>
/// (InMemory provider and null-context repository stubs).
/// </summary>
public class EquityIssuerRepositoryGetUsByTickersTests
{
    private static DbContextOptions<EquiblesFinancialDbContext> NewDbOptions() =>
        new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot())
            .EnableServiceProviderCaching(false)
            .Options;

    private static EquiblesFinancialDbContext NewContext(
        DbContextOptions<EquiblesFinancialDbContext> options
    )
    {
        var context = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[] { new CommonStocksModuleConfiguration() }
        );
        context.Database.EnsureCreated();
        return context;
    }

    [Fact]
    public async Task GetUsByTickers_InMemory_MatchesDirectoryAndReferenceUsListingsOnly()
    {
        var options = NewDbOptions();
        var primaryAndSecondary = EquityIssuerSeed.Create(
            Ticker: "GOOG",
            Name: "Alphabet Inc",
            SecondaryTickers: ["GOOGL"]
        );
        var referenceOnly = EquityIssuerSeed.Create(
            Ticker: "MAIN",
            Name: "Reference Holder Inc",
            ReferenceTickers: ["REFX"]
        );
        var unlistedSecondary = EquityIssuerSeed.Create(Ticker: "CORE", Name: "Core Inc");
        unlistedSecondary
            .Securities[0]
            .Listings.Add(
                new EquityListing
                {
                    Security = unlistedSecondary.Securities[0],
                    EquitySecurityId = unlistedSecondary.Securities[0].Id,
                    Ticker = "UNLISTED",
                    MarketCountryCode = "US",
                    IsDirectoryListed = false,
                    IsReferenceListed = false,
                }
            );
        var foreignVenue = EquityIssuerSeed.Create(
            Ticker: "FRONLY",
            Name: "Paris SA",
            MarketCountryCode: "FR",
            MarketIdentifierCode: "XPAR",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        var homePresented = EquityIssuerSeed.Create(Ticker: "HOMEUS", Name: "Cross Border Ltd");
        EquityIssuerSeed.PresentAtHome(homePresented, "HOMECA");
        var delisted = EquityIssuerSeed.Create(
            Ticker: "DEAD",
            Name: "Delisted Corp",
            Active: false
        );

        await using (var seed = NewContext(options))
        {
            seed.AddRange(
                primaryAndSecondary,
                referenceOnly,
                unlistedSecondary,
                foreignVenue,
                homePresented,
                delisted
            );
            await seed.SaveChangesAsync();
        }

        await using var context = NewContext(options);
        var sut = new EquityIssuerRepository(context);

        var matched = await sut.GetUsByTickers([
                "GOOG",
                "GOOGL",
                "GOOG",
                "REFX",
                "UNLISTED",
                "FRONLY",
                "HOMECA",
                "HOMEUS",
                "DEAD",
                "goog",
            ])
            .Select(issuer => issuer.Id)
            .ToListAsync();

        matched
            .Should()
            .BeEquivalentTo([primaryAndSecondary.Id, referenceOnly.Id, homePresented.Id]);
        (await sut.GetUsByTickers(["goog"]).ToListAsync()).Should().BeEmpty();
        (await sut.GetUsByTickers([]).ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public void GetUsByTickers_NullDbContextStub_FallsBackToNavigationPredicate()
    {
        var apple = EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple Inc");
        var alphabet = EquityIssuerSeed.Create(
            Ticker: "GOOG",
            Name: "Alphabet Inc",
            SecondaryTickers: ["GOOGL"]
        );
        var referenceHolder = EquityIssuerSeed.Create(
            Ticker: "BASE",
            Name: "Base Corp",
            ReferenceTickers: ["REF1"]
        );
        var foreignListingOnUsCompany = EquityIssuerSeed.Create(Ticker: "USCO", Name: "US Co");
        EquityIssuerSeed.PresentAtHome(foreignListingOnUsCompany, "CACO");

        var sut = Substitute.For<EquityIssuerRepository>((EquiblesFinancialDbContext)null);
        sut.GetCurrentUsListedCompanies()
            .Returns(
                new[] { apple, alphabet, referenceHolder, foreignListingOnUsCompany }.AsQueryable()
            );

        var results = sut.GetUsByTickers(["AAPL", "GOOGL", "REF1", "CACO", "aapl"]).ToList();

        results
            .Select(issuer => issuer.Id)
            .Should()
            .BeEquivalentTo([apple.Id, alphabet.Id, referenceHolder.Id]);
        sut.GetUsByTickers([]).ToList().Should().BeEmpty();
    }
}
