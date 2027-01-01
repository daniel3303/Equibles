using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Mcp;
using Equibles.Prices.Data;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Captures;
using Equibles.Prices.Mcp.Contracts;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Equibles.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Equibles.UnitTests.Mcp;

// GetLatestClosingPrices hands a host the rendered closing-price rows, unresolved symbols, release note,
// and unread overflow count, and records nothing when no listing produces a price row.
public class StockPriceToolsLatestClosingPricesCaptureTests
{
    [Fact]
    public async Task GetLatestClosingPrices_SingleUsListing_RecordsExactRowAndMetrics()
    {
        await using var ctx = NewPriceContext();
        var stock = EquityIssuerSeed.Create(Ticker: "NVDA", Name: "Nvidia Corp", Cik: "0001045810");
        ctx.Add(stock);
        ctx.SaveChanges();
        var listing = NativeListingSeed.ForStock(ctx, stock);
        ctx.AddRange(
            Bar(listing.Id, new DateOnly(2025, 4, 9), 90m, 500_000),
            Bar(listing.Id, new DateOnly(2025, 11, 5), 140m, 800_000),
            Bar(listing.Id, new DateOnly(2026, 4, 8), 100m, 1_100_000),
            Bar(listing.Id, new DateOnly(2026, 4, 9), 110m, 1_500_000)
        );
        ctx.SaveChanges();

        using var scope = McpResultCapture.Begin();
        var text = await Prices(ctx).GetLatestClosingPrices(["NVDA"]);

        var capture = scope.Get<LatestClosingPricesCapture>();
        capture.Should().NotBeNull();
        capture.UnresolvedTickers.Should().BeEmpty();
        capture.HoldNote.Should().BeNull();
        capture.UnreadCount.Should().Be(0);
        capture.Rows.Should().ContainSingle();
        var row = capture.Rows[0];
        row.ListingId.Should().Be(listing.Id);
        row.Symbol.Should().Be("NVDA");
        row.Name.Should().Be("Nvidia Corp");
        row.IsVenue.Should().BeFalse();
        row.Currency.Should().Be("USD");
        row.Date.Should().Be(new DateOnly(2026, 4, 9));
        row.Close.Should().Be(110m);
        row.PreviousClose.Should().Be(100m);
        row.Change.Should().Be(10m);
        row.ChangePercent.Should().Be(10m);
        row.Volume.Should().Be(1_500_000);
        row.High52Week.Should().Be(140m);
        row.Low52Week.Should().Be(90m);
        row.Short52WeekWindow.Should().BeFalse();
        row.SplitLimited52WeekWindow.Should().BeFalse();
        row.ChangeAcrossSplit.Should().BeFalse();
        row.QuotationUnit.Should().BeNull();
        text.Should().Contain("| NVDA | 2026-04-09 | 110.00 | +10.00 | +10.00% |");
    }

    [Fact]
    public async Task GetLatestClosingPrices_MultiTickerWithVenuesAndUnresolved_RecordsRenderedOrder()
    {
        await using var ctx = NewPriceContext();
        var us = EquityIssuerSeed.Create(
            Ticker: "BRK-B",
            Name: "Berkshire Hathaway Inc.",
            Cik: "0001067983",
            SecondaryTickers: ["BRK-A"]
        );
        var paris = EquityIssuerSeed.Create(
            Ticker: "AIR",
            Name: "Airbus SE",
            MarketCountryCode: "FR",
            MarketIdentifierCode: "XPAR",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        paris.Presentation.Listing.IdentitySourceUrl = "https://example.test/amf/air";
        var london = EquityIssuerSeed.Create(
            Ticker: "BP",
            Name: "BP p.l.c.",
            MarketCountryCode: "GB",
            MarketIdentifierCode: "XLON",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "GBP",
            QuoteUnitMultiplier: 0.01m
        );
        london.Presentation.Listing.IdentitySourceUrl = "https://example.test/fca/bp";
        ctx.AddRange(us, paris, london);
        ctx.SaveChanges();

        var brkA = us.Securities.SelectMany(s => s.Listings).Single(l => l.Ticker == "BRK-A");
        ctx.AddRange(
            Bar(brkA.Id, new DateOnly(2026, 4, 8), 700_000m, 100),
            Bar(brkA.Id, new DateOnly(2026, 4, 9), 707_000m, 120),
            Bar(paris.Presentation.Listing.Id, new DateOnly(2026, 4, 8), 160m, 50_000),
            Bar(paris.Presentation.Listing.Id, new DateOnly(2026, 4, 9), 164m, 60_000),
            Bar(london.Presentation.Listing.Id, new DateOnly(2026, 4, 9), 425.5m, 90_000)
        );
        ctx.SaveChanges();

        using var scope = McpResultCapture.Begin();
        await Prices(ctx).GetLatestClosingPrices(["BRK.A", "ZZZZ", "XPAR:AIR", "XLON:BP", "^GSPC"]);

        var capture = scope.Get<LatestClosingPricesCapture>();
        capture.Should().NotBeNull();
        capture.UnresolvedTickers.Should().Equal("ZZZZ", "^GSPC");
        capture.Rows.Select(r => r.Symbol).Should().Equal("BRK-A", "XPAR:AIR", "XLON:BP");

        var brkRow = capture.Rows[0];
        brkRow.ListingId.Should().Be(brkA.Id);
        brkRow.Name.Should().BeNull();
        brkRow.IsVenue.Should().BeFalse();
        brkRow.Currency.Should().Be("USD");
        brkRow.QuotationUnit.Should().BeNull();
        brkRow.Short52WeekWindow.Should().BeTrue();

        var parisRow = capture.Rows[1];
        parisRow.ListingId.Should().Be(paris.Presentation.Listing.Id);
        parisRow.Name.Should().Be("Airbus SE");
        parisRow.IsVenue.Should().BeTrue();
        parisRow.Currency.Should().Be("EUR");
        parisRow.QuotationUnit.Should().Be("EUR");
        parisRow.PreviousClose.Should().Be(160m);
        parisRow.Change.Should().Be(4m);
        parisRow.ChangePercent.Should().Be(2.5m);
        parisRow.Short52WeekWindow.Should().BeTrue();

        var londonRow = capture.Rows[2];
        londonRow.ListingId.Should().Be(london.Presentation.Listing.Id);
        londonRow.Name.Should().Be("BP p.l.c.");
        londonRow.IsVenue.Should().BeTrue();
        londonRow.Currency.Should().Be("GBP");
        londonRow.QuotationUnit.Should().Be("GBX (pence; 100 GBX = 1 GBP)");
        londonRow.PreviousClose.Should().BeNull();
        londonRow.Change.Should().BeNull();
        londonRow.ChangePercent.Should().BeNull();
    }

    [Fact]
    public async Task GetLatestClosingPrices_SplitOnLatestSession_RecordsSplitFlagsAndNullChange()
    {
        await using var ctx = NewPriceContext();
        var stock = EquityIssuerSeed.Create(Ticker: "SPLT", Name: "Split Corp", Cik: "0000000009");
        ctx.Add(stock);
        ctx.SaveChanges();
        var listing = NativeListingSeed.ForStock(ctx, stock);
        ctx.AddRange(
            Bar(listing.Id, new DateOnly(2025, 4, 9), 200m, 1000),
            Bar(listing.Id, new DateOnly(2026, 4, 8), 220m, 1000),
            Bar(listing.Id, new DateOnly(2026, 4, 9), 112m, 2000)
        );
        ctx.Add(
            new StockSplit
            {
                EquityIssuerId = stock.Id,
                EquityListingId = listing.Id,
                PriceSeriesTicker = "SPLT",
                EffectiveDate = new DateOnly(2026, 4, 9),
                Numerator = 2m,
                Denominator = 1m,
                Source = StockSplitSource.External,
            }
        );
        ctx.SaveChanges();

        using var scope = McpResultCapture.Begin();
        await Prices(ctx).GetLatestClosingPrices(["SPLT"]);

        var capture = scope.Get<LatestClosingPricesCapture>();
        capture.Should().NotBeNull();
        var row = capture.Rows[0];
        row.PreviousClose.Should().BeNull();
        row.Change.Should().BeNull();
        row.ChangePercent.Should().BeNull();
        row.ChangeAcrossSplit.Should().BeTrue();
        row.SplitLimited52WeekWindow.Should().BeTrue();
        row.Short52WeekWindow.Should().BeFalse();
        row.High52Week.Should().Be(112m);
        row.Low52Week.Should().Be(112m);
    }

    [Fact]
    public async Task GetLatestClosingPrices_WithHoldNoteAndOverflowTickers_RecordsHoldAndUnreadCount()
    {
        await using var ctx = NewPriceContext();
        var stock = EquityIssuerSeed.Create(Ticker: "AAPL", Name: "Apple Inc.", Cik: "0000320193");
        ctx.Add(stock);
        ctx.SaveChanges();
        var listing = NativeListingSeed.ForStock(ctx, stock);
        ctx.AddRange(
            Bar(listing.Id, new DateOnly(2026, 4, 8), 180m, 1000),
            Bar(listing.Id, new DateOnly(2026, 4, 9), 185m, 1000)
        );
        ctx.SaveChanges();

        var release = Substitute.For<IDailyBarRelease>();
        release
            .GetHold(Arg.Any<CancellationToken>())
            .Returns(new DailyBarHold(new DateOnly(2026, 4, 9), "Latest session is held."));

        var tickers = new[] { "AAPL" }
            .Concat(Enumerable.Range(1, 26).Select(i => $"MISS{i}"))
            .ToArray();

        using var scope = McpResultCapture.Begin();
        await Prices(ctx, release).GetLatestClosingPrices(tickers);

        var capture = scope.Get<LatestClosingPricesCapture>();
        capture.Should().NotBeNull();
        capture.HoldNote.Should().Be("Latest session is held.");
        capture.UnreadCount.Should().Be(2);
        capture.Rows.Should().ContainSingle();
        capture.Rows[0].Date.Should().Be(new DateOnly(2026, 4, 8));
        capture.UnresolvedTickers.Should().HaveCount(24);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("^GSPC")]
    [InlineData("ZZZZ")]
    public async Task GetLatestClosingPrices_NoResolvedPriceRows_RecordsNothing(string input)
    {
        await using var ctx = NewPriceContext();

        using var scope = McpResultCapture.Begin();
        await Prices(ctx).GetLatestClosingPrices(input == null ? null : new[] { input });

        scope.Results.Should().BeEmpty();
    }

    [Fact]
    public async Task GetLatestClosingPrices_ListingWithoutBars_RecordsNothing()
    {
        await using var ctx = NewPriceContext();
        var stock = EquityIssuerSeed.Create(Ticker: "EMPTY", Name: "Empty Corp", Cik: "0000000010");
        ctx.Add(stock);
        ctx.SaveChanges();
        NativeListingSeed.ForStock(ctx, stock);

        using var scope = McpResultCapture.Begin();
        var text = await Prices(ctx).GetLatestClosingPrices(["EMPTY"]);

        text.Should().Contain("| EMPTY | — | No data |");
        scope.Results.Should().BeEmpty();
    }

    private static EquityDailyStockPrice Bar(
        Guid listingId,
        DateOnly date,
        decimal close,
        long volume
    ) =>
        new()
        {
            EquityListingId = listingId,
            Date = date,
            Open = close,
            High = close,
            Low = close,
            Close = close,
            AdjustedClose = close,
            Volume = volume,
        };

    private static StockPriceTools Prices(
        EquiblesFinancialDbContext ctx,
        IDailyBarRelease release = null
    ) =>
        new(
            new EquityDailyStockPriceRepository(ctx),
            new EquityIssuerRepository(ctx),
            new StockSplitRepository(ctx),
            new ErrorManager(null),
            NullLogger<StockPriceTools>.Instance,
            releases: release == null ? null : [release]
        );

    private static EquiblesFinancialDbContext NewPriceContext()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot())
            .EnableServiceProviderCaching(false)
            .Options;
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
                new PricesModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }
}
