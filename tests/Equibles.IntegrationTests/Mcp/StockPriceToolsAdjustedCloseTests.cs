using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Pins the adjusted-close rule on GetStockPrices (#7058/#7088).
/// <para>
/// Captured splits and cash dividends trigger a full-series provider-history refresh, but the
/// stored rows do not certify which split basis the provider returned. The tool exposes the
/// closes adjusted for splits and cash dividends without promising a universally consistent total-return window.
/// </para>
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsAdjustedCloseTests : ParadeDbMcpTestBase
{
    public StockPriceToolsAdjustedCloseTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private StockPriceTools Sut() =>
        new(
            new EquityDailyStockPriceRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new Equibles.CorporateActions.Repositories.StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>()
        );

    [Fact]
    public async Task GetStockPrices_WhenTheWindowHoldsAnAdjustment_RendersTheAdjustedClose()
    {
        EquityIssuer stock = await SeedPrices(adjustedOffset: -3m);

        var result = await Sut()
            .GetStockPrices(
                stock.Presentation.Listing.Ticker,
                startDate: "2025-01-06",
                endDate: "2025-01-20"
            );

        result.Should().Contain("| Date | Open | High | Low | Close | Adj Close | Volume |");
        result.Should().Contain("97.00");
        result
            .Should()
            .Contain("Adj Close is the closing price adjusted for splits and cash dividends.");
        result.Should().Contain("full-history refresh");
        result.Should().Contain("stored rows do not certify which split basis");
        result.Should().Contain("Do not infer a consistent total-return window");
        result.Should().NotContain("Once pending actions reconcile");
    }

    [Fact]
    public async Task GetStockPrices_WhenNothingWasAdjusted_OmitsTheColumnAndSaysWhy()
    {
        // This stored window has an identical adjusted series, so the column would repeat Close.
        EquityIssuer stock = await SeedPrices(adjustedOffset: 0m);

        var result = await Sut()
            .GetStockPrices(
                stock.Presentation.Listing.Ticker,
                startDate: "2025-01-06",
                endDate: "2025-01-20"
            );

        result.Should().Contain("| Date | Open | High | Low | Close | Volume |");
        result.Should().NotContain("| Date | Open | High | Low | Close | Adj Close | Volume |");
        result.Should().Contain("Adj Close equals Close on every row shown");
        result.Should().Contain("splits and cash dividends trigger a full-history refresh");
        result
            .Should()
            .Contain("equality does not prove that a split-spanning window uses one basis");
    }

    [Fact]
    public async Task GetStockPrices_EqualAdjustedClose_DoesNotCertifySplitBasis()
    {
        EquityIssuer stock = await SeedPrices(adjustedOffset: 0m);

        var result = await Sut()
            .GetStockPrices(
                stock.Presentation.Listing.Ticker,
                startDate: "2025-01-06",
                endDate: "2025-01-20"
            );

        result
            .Should()
            .Contain("equality does not prove that a split-spanning window uses one basis");
        result.Should().NotContain("Once pending actions reconcile");
    }

    // The exchange's closing price lies above every price traded on the last day, so the row reads as an error unless the
    // answer says which of the figures are trades.
    [Theory]
    [InlineData("daily")]
    [InlineData("weekly")]
    public async Task GetStockPrices_CloseOutsideTheTradedRange_SaysWhy(string interval)
    {
        EquityIssuer stock = await SeedPrices(adjustedOffset: 0m);
        var last = DbContext
            .Set<EquityDailyStockPrice>()
            .OrderByDescending(price => price.Date)
            .First();
        (last.Close, last.AdjustedClose) = (101.5m, 101.5m);
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetStockPrices(
                stock.Presentation.Listing.Ticker,
                startDate: "2025-01-06",
                endDate: "2025-01-20",
                interval: interval
            );

        result.Should().Contain("| 101.00 | 99.00 | 101.50 |");
        result
            .Should()
            .Contain(
                "Close lies outside High and Low on 2025-01-15: it is the published closing price"
            );
    }

    [Fact]
    public async Task GetStockPrices_EveryCloseInsideItsRange_SaysNothingOfIt()
    {
        EquityIssuer stock = await SeedPrices(adjustedOffset: 0m);

        var result = await Sut()
            .GetStockPrices(
                stock.Presentation.Listing.Ticker,
                startDate: "2025-01-06",
                endDate: "2025-01-20"
            );

        result.Should().NotContain("lies outside High and Low");
    }

    // 2025-01-13 is the Monday that opens its week, so the weekly bar has no open either.
    [Theory]
    [InlineData(
        "daily",
        "| 2025-01-13 | — | 101.00 | 99.00 | 100.00 |",
        "2025-01-13",
        "the session"
    )]
    [InlineData(
        "weekly",
        "| 2025-01-15* | 2025-01-13 | — | 101.00 | 99.00 | 100.00 |",
        "2025-01-15",
        "the bar's first session"
    )]
    public async Task GetStockPrices_AWithheldOpen_ShowsADashAndSaysWhy(
        string interval,
        string row,
        string date,
        string session
    )
    {
        EquityIssuer stock = await SeedPrices(adjustedOffset: 0m);
        var monday = DbContext
            .Set<EquityDailyStockPrice>()
            .Single(price => price.Date == new DateOnly(2025, 1, 13));
        monday.Open = null;
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetStockPrices(
                stock.Presentation.Listing.Ticker,
                startDate: "2025-01-06",
                endDate: "2025-01-15",
                interval: interval
            );

        result.Should().Contain(row);
        result
            .Should()
            .Contain(
                $"Open is withheld (—) on {date}: the opening price reported for {session} fell just outside"
            );
    }

    [Fact]
    public async Task GetStockPrices_EveryOpenStated_SaysNothingOfAWithheldOne()
    {
        EquityIssuer stock = await SeedPrices(adjustedOffset: 0m);

        var result = await Sut()
            .GetStockPrices(
                stock.Presentation.Listing.Ticker,
                startDate: "2025-01-06",
                endDate: "2025-01-20"
            );

        result.Should().NotContain("Open is withheld");
    }

    private async Task<EquityIssuer> SeedPrices(decimal adjustedOffset)
    {
        EquityIssuer stock = MakeStock();
        DbContext.Set<EquityIssuer>().Add(stock);
        await DbContext.SaveChangesAsync();

        var start = new DateOnly(2025, 1, 6);
        for (var i = 0; i < 10; i++)
        {
            DbContext
                .Set<EquityDailyStockPrice>()
                .Add(
                    new EquityDailyStockPrice
                    {
                        Listing = Equibles.TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            stock,
                            null
                        ),
                        Date = start.AddDays(i),
                        Open = 100m,
                        High = 101m,
                        Low = 99m,
                        Close = 100m,
                        AdjustedClose = 100m + adjustedOffset,
                        Volume = 1_000,
                    }
                );
        }
        await DbContext.SaveChangesAsync();
        return stock;
    }

    private static EquityIssuer MakeStock() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc",
            Cik: "0000320193"
        );
}
