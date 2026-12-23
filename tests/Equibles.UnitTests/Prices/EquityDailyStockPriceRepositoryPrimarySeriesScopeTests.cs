using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Data;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Prices;

/// <summary>
/// Pins the market scope of the issuer-level price reads. Every caller of GetPrimarySeries is a
/// US aggregate (dashboards, screener, index forecasts, insider price backfills), so a verified
/// venue presentation listing must never contribute its EUR series to them; venue pages read by
/// listing id, which stays unscoped.
/// </summary>
public class EquityDailyStockPriceRepositoryPrimarySeriesScopeTests
{
    private static readonly DateOnly Date = new(2026, 9, 15);

    [Fact]
    public async Task GetPrimarySeries_ReturnsOnlyUsPresentationRows()
    {
        await using var db = NewDb();
        var (us, venue) = await Seed(db);
        var repo = new EquityDailyStockPriceRepository(db);

        var primary = await repo.GetPrimarySeries().Select(p => p.EquityListingId).ToListAsync();
        var all = await repo.GetAllSeries().CountAsync();
        var byVenueListing = await repo.GetByListing(venue.Presentation.EquityListingId)
            .CountAsync();
        var venueIssuerLevel = await repo.GetByStock(venue).CountAsync();
        var usIssuerLevel = await repo.GetByStock(us).CountAsync();

        primary.Should().Equal(us.Presentation.EquityListingId);
        all.Should().Be(2);
        byVenueListing.Should().Be(1);
        venueIssuerLevel.Should().Be(0);
        usIssuerLevel.Should().Be(1);
    }

    // The issuer-level read feeds dollar figures, so a company its home listing presents reads its silent US line, never the
    // home listing's own currency.
    [Fact]
    public async Task GetByStock_HomeListingStandsIn_ReadsTheUsLine()
    {
        await using var db = NewDb();
        var (us, venue) = await Seed(db);
        var home = venue.Presentation.Listing;
        us.Presentation.PreviousListing = us.Presentation.Listing;
        us.Presentation.PreviousEquityListingId = us.Presentation.EquityListingId;
        us.Presentation.Listing = home;
        us.Presentation.EquityListingId = home.Id;

        var read = await new EquityDailyStockPriceRepository(db)
            .GetByStock(us)
            .Select(price => price.SourceTicker)
            .ToListAsync();

        read.Should().Equal("AAPL");
    }

    [Fact]
    public async Task GetPrimarySeries_MovedFromOneUsLineToAnother_LeavesOutTheLineItLeft()
    {
        await using var db = NewDb();
        EquityIssuer moved = EquityIssuerSeed.Create(
            Ticker: "NEWT",
            Name: "Moved Inc.",
            SecondaryTickers: ["OLDT"]
        );
        var old = moved
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == "OLDT");
        moved.Presentation.PreviousListing = old;
        db.Add(moved);
        db.AddRange(Row(moved.Presentation.Listing, Date, "NEWT"), Row(old, Date, "OLDT"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var read = await new EquityDailyStockPriceRepository(db)
            .GetPrimarySeries()
            .Select(price => price.SourceTicker)
            .ToListAsync();

        read.Should().Equal("NEWT");
    }

    // The exact-ticker read names one listing from the loaded graph: the secondary series
    // never falls through to the primary, and a ticker two of the filer's US listings share
    // keeps answering with no series.
    [Fact]
    public async Task GetByStock_ExactTicker_ReadsTheOneListingAndRefusesASharedTicker()
    {
        await using var db = NewDb();
        EquityIssuer filer = EquityIssuerSeed.Create(
            Ticker: "BRK-B",
            Name: "Berkshire Hathaway Inc.",
            SecondaryTickers: ["BRK-A"]
        );
        var primary = filer.Presentation.Listing;
        var secondary = filer
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == "BRK-A");
        db.Add(filer);
        db.AddRange(Row(primary, Date, "BRK-B"), Row(secondary, Date, "BRK-A"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var repo = new EquityDailyStockPriceRepository(db);

        var primaryRows = await repo.GetByStock(filer).Select(p => p.SourceTicker).ToListAsync();
        var secondaryRows = await repo.GetByStock(filer, "BRK-A")
            .Select(p => p.SourceTicker)
            .ToListAsync();
        var latest = await repo.GetLatestDate(filer).ToListAsync();

        var duplicate = new EquityListing
        {
            EquitySecurityId = secondary.EquitySecurityId,
            Ticker = "BRK-A",
            MarketCountryCode = "US",
            MarketIdentifierCode = "XNAS",
            IsDirectoryListed = true,
        };
        db.Add(duplicate);
        db.Add(Row(duplicate, Date, "BRK-A"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var reloaded = await new EquityIssuerRepository(db)
            .GetAll()
            .SingleAsync(issuer => issuer.Id == filer.Id);
        var shared = await repo.GetByStock(reloaded, "BRK-A").CountAsync();

        primaryRows.Should().Equal("BRK-B");
        secondaryRows.Should().Equal("BRK-A");
        latest.Should().Equal(Date);
        shared.Should().Be(0);
    }

    [Fact]
    public async Task GetLatestDateAcrossAllStocks_IgnoresANewerVenueBar()
    {
        await using var db = NewDb();
        var (_, venue) = await Seed(db);
        db.Add(Row(venue.Presentation.Listing, Date.AddDays(1), "XLIS:PTEDP0AM0009"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var repo = new EquityDailyStockPriceRepository(db);

        var latest = await repo.GetLatestDateAcrossAllStocks().ToListAsync();

        latest.Should().Equal(Date);
    }

    private static async Task<(EquityIssuer Us, EquityIssuer Venue)> Seed(
        EquiblesFinancialDbContext db
    )
    {
        EquityIssuer us = EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple Inc.");
        EquityIssuer venue = EquityIssuerSeed.Create(
            Ticker: "EDP",
            Name: "EDP - Energias de Portugal, S.A.",
            Isin: "PTEDP0AM0009",
            MarketCountryCode: "PT",
            MarketIdentifierCode: "XLIS",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        db.AddRange(us, venue);
        db.AddRange(
            Row(us.Presentation.Listing, Date, "AAPL"),
            Row(venue.Presentation.Listing, Date, "EDP")
        );
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (us, venue);
    }

    private static EquityDailyStockPrice Row(
        EquityListing listing,
        DateOnly date,
        string sourceTicker
    ) =>
        new()
        {
            EquityListingId = listing.Id,
            SourceTicker = sourceTicker,
            Date = date,
            Open = 10,
            High = 10,
            Low = 10,
            Close = 10,
            AdjustedClose = 10,
            Volume = 100,
        };

    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new PricesModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }
}
