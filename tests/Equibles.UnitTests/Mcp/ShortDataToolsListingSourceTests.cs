using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Contracts;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data;
using Equibles.Errors.Repositories;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.Data;
using Equibles.Finra.Mcp.Contracts;
using Equibles.Finra.Mcp.Tools;
using Equibles.Finra.Repositories;
using Equibles.Media.Data;
using Equibles.Prices.Repositories;
using Equibles.Sec.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Mcp;

// A listing outside the US has no FINRA short interest: GetShortInterest hands it, with the checked arguments, to the
// source the host registered, and says plainly when no source is registered instead of answering with an empty table.
public class ShortDataToolsListingSourceTests
{
    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new FinraModuleConfiguration(),
                new ErrorsModuleConfiguration(),
                new MediaModuleConfiguration(),
            }
        );
        db.Database.EnsureCreated();
        return db;
    }

    private static ShortDataTools Sut(
        EquiblesFinancialDbContext db,
        IListingShortSource source = null
    ) =>
        new(
            new DailyShortVolumeRepository(db),
            new ShortInterestRepository(db),
            new EquityIssuerRepository(db),
            new ShortSqueezeScoreManager(
                new ShortInterestRepository(db),
                new DailyShortVolumeRepository(db),
                new EquityIssuerRepository(db),
                new StockSplitRepository(db),
                new FailToDeliverRepository(db),
                new EquityDailyStockPriceRepository(db),
                []
            ),
            new StockSplitRepository(db),
            new MemoryCache(new MemoryCacheOptions()),
            [],
            new ErrorManager(new ErrorRepository(db)),
            Substitute.For<ILogger<ShortDataTools>>(),
            source
        );

    private static IListingShortSource Source()
    {
        var source = Substitute.For<IListingShortSource>();
        source
            .Read(Arg.Any<ListingShortQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => $"read {call.Arg<ListingShortQuery>().Symbol}");
        return source;
    }

    private static async Task<EquityIssuer> SeedVenue(
        EquiblesFinancialDbContext db,
        string ticker,
        string country,
        string mic,
        string name
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            MarketCountryCode: country,
            MarketIdentifierCode: mic,
            IdentityState: EquityIdentityState.Verified
        );
        db.Add(issuer);
        await db.SaveChangesAsync();
        return issuer;
    }

    [Fact]
    public async Task VenueSymbol_ReachesTheHostSource_WithTheCheckedArguments()
    {
        await using var db = NewDb();
        var issuer = await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");
        var source = Source();

        var result = await Sut(db, source)
            .GetShortInterest(
                "XTSE:RY",
                startDate: "2025-01-01",
                endDate: "2026-03-31",
                maxResults: 9999,
                offset: -4
            );

        result.Should().Be("read XTSE:RY");
        await source
            .Received(1)
            .Read(
                Arg.Is<ListingShortQuery>(query =>
                    query.Issuer.Id == issuer.Id
                    && query.Listing.MarketIdentifierCode == "XTSE"
                    && query.Symbol == "XTSE:RY"
                    && query.MaxResults == 500
                    && query.Offset == 0
                    && query.FromDate == new DateOnly(2025, 1, 1)
                    && query.ToDate == new DateOnly(2026, 3, 31)
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task ProviderSuffix_AfterAUsMiss_ReadsTheListingItNames()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");

        var result = await Sut(db, Source()).GetShortInterest("RY.TO");

        result.Should().Be("read XTSE:RY");
    }

    [Fact]
    public async Task VenueSymbol_WithNoSourceRegistered_SaysOnlyUsListingsAreCovered()
    {
        await using var db = NewDb();
        await SeedVenue(db, "BP", "GB", "XLON", "BP p.l.c.");

        var result = await Sut(db).GetShortInterest("XLON:BP");

        result
            .Should()
            .Be(
                "No short-interest regime is covered for XLON:BP (BP p.l.c.), so nothing here says how much of it is sold "
                    + "short. Short interest covers US listings (FINRA)."
            );
    }

    [Fact]
    public async Task VenueSymbol_InvalidDate_IsRefusedBeforeTheSourceReads()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");
        var source = Source();

        var invalid = await Sut(db, source).GetShortInterest("XTSE:RY", startDate: "soon");
        var reversed = await Sut(db, source)
            .GetShortInterest("XTSE:RY", startDate: "2026-02-01", endDate: "2026-01-01");

        invalid.Should().Contain("startDate");
        reversed.Should().StartWith("startDate 2026-02-01 is after endDate 2026-01-01");
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingShortQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownVenueSymbol_AnswersTheListingMiss()
    {
        await using var db = NewDb();
        var outcome = AnswerOutcome.Begin();

        var result = await Sut(db, Source()).GetShortInterest("XTSE:NOPE");

        result.Should().StartWith("Listing 'XTSE:NOPE' not found.");
        outcome.Read().Should().Be((AnswerOutcome.UnknownIdentifier, "XTSE:NOPE"));
    }

    // A date range that holds no settlement of a listing FINRA does report is a narrow range, not short interest
    // reported only abroad: the answer keeps to the range and names no listing elsewhere.
    [Fact]
    public async Task UsTicker_WithSettlementsOutsideTheDateRange_NamesNoListingElsewhere()
    {
        await using var db = NewDb();
        var apple = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        db.AddRange(
            apple,
            new Equibles.Finra.Data.Models.ShortInterest
            {
                Listing = apple.Presentation.Listing,
                ListedTicker = "AAPL",
                SettlementDate = new DateOnly(2020, 1, 15),
                CurrentShortPosition = 1_000_000,
                PreviousShortPosition = 900_000,
                ChangeInShortPosition = 100_000,
                AverageDailyVolume = 5_000_000,
                DaysToCover = 1.2m,
            }
        );
        await db.SaveChangesAsync();
        var source = Source();

        var result = await Sut(db, source)
            .GetShortInterest("AAPL", startDate: "2026-01-01", endDate: "2026-01-31");

        result.Should().Be("No short interest data found for AAPL in the specified date range.");
        await source
            .DidNotReceive()
            .ListingsElsewhere(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>());
    }

    private static async Task SeedApple(EquiblesFinancialDbContext db)
    {
        db.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "AAPL",
                Name: "Apple Inc.",
                Cik: "0000320193"
            )
        );
        await db.SaveChangesAsync();
    }

    // A company may have its short interest reported only on its listing abroad: a US ticker with no FINRA rows ends with
    // the host's pointer to the company's covered listings outside the US, resolved from the issuer.
    [Fact]
    public async Task UsTicker_WithNoRows_EndsWithTheListingsTheHostCoversElsewhere()
    {
        await using var db = NewDb();
        await SeedApple(db);
        var source = Source();
        source
            .ListingsElsewhere(Arg.Any<EquityIssuer>(), Arg.Any<CancellationToken>())
            .Returns(call => $"Ask about {call.Arg<EquityIssuer>().Name} with XTSE:AAPL.");

        var result = await Sut(db, source).GetShortInterest("AAPL");

        result
            .Should()
            .Be(
                "No short interest data found for AAPL in the specified date range. Ask about Apple Inc. with XTSE:AAPL."
            );
        await source
            .DidNotReceive()
            .Read(Arg.Any<ListingShortQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UsTicker_OffsetPastTheEnd_SaysThereAreNoMoreRows()
    {
        await using var db = NewDb();
        await SeedApple(db);

        var result = await Sut(db, Source()).GetShortInterest("AAPL", offset: 30);

        result
            .Should()
            .Be(
                "No results at offset 30 - only 0 settlements in the range for AAPL; lower offset."
            );
    }

    [Fact]
    public async Task UsOnlyRead_ForAListingOutsideTheUs_NamesTheReadThatCoversIt()
    {
        await using var db = NewDb();
        await SeedVenue(db, "RY", "CA", "XTSE", "Royal Bank of Canada");

        var withSource = await Sut(db, Source()).GetShortVolume("XTSE:RY");
        var withoutSource = await Sut(db).GetShortVolume("XTSE:RY");

        withSource
            .Should()
            .EndWith(
                "For a listing outside the US, GetShortInterest reads the short interest its regulators publish."
            );
        withoutSource.Should().NotContain("GetShortInterest");
    }
}
