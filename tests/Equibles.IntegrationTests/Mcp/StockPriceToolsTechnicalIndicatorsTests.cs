using System.Globalization;
using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Pins GetTechnicalIndicators end-to-end against ParadeDB: ticker resolution, the warm-up read, the catalogue maths,
/// split handling and the Markdown table all run through the real pipeline.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsTechnicalIndicatorsTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly Start = new(2025, 1, 6);

    public StockPriceToolsTechnicalIndicatorsTests(ParadeDbFixture fixture)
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
    public async Task GetTechnicalIndicators_UnknownTicker_ReturnsNotFoundMessage()
    {
        var result = await Sut().GetTechnicalIndicators("ZZZZ", "rsi");

        result.Should().Be("Stock 'ZZZZ' not found.");
    }

    [Fact]
    public async Task GetTechnicalIndicators_NoPrices_ReturnsEmptyRangeMessage()
    {
        await Seed(0);

        var result = await Sut()
            .GetTechnicalIndicators("AAPL", "rsi", startDate: "2026-04-01", endDate: "2026-04-30");

        result.Should().Contain("No price data found for AAPL");
    }

    [Fact]
    public async Task GetTechnicalIndicators_AnInvalidList_IsRefusedBeforeAnyLookup()
    {
        var result = await Sut().GetTechnicalIndicators("ZZZZ", "rsi, vwap");

        result.Should().StartWith("Unknown indicator 'vwap'.");
    }

    [Fact]
    public async Task GetTechnicalIndicators_SeveralIndicators_PrintOneTableNewestFirst()
    {
        await Seed(40, i => 100m + i);

        var result = await Sut()
            .GetTechnicalIndicators(
                "AAPL",
                "sma(5), stoch(14,3), obv",
                startDate: Date(0),
                endDate: Date(40),
                maxResults: 5
            );

        result
            .Should()
            .Contain("Technical indicators for AAPL (Apple Inc): SMA(5), Stoch(14,3), OBV");
        result
            .Should()
            .Contain("| Date | Close | SMA(5) | Stoch(14,3) %K | Stoch(14,3) %D | OBV |");
        var rows = result.Split('\n').Where(line => line.StartsWith("| 2025-")).ToList();
        rows.Should().HaveCount(5);
        // Newest bar: closes 135..139 average 137, a close at the top of a rising range reads 100 on the
        // stochastic, and OBV adds 1,000 shares on each of the 39 up days after its zero anchor.
        rows[0].Should().Be($"| {Date(39)} | 139.00 | 137.00 | 100.00 | 100.00 | 39,000 |");
        result.Should().Contain($"OBV is a running total counted from {Date(0)}");
    }

    [Fact]
    public async Task GetTechnicalIndicators_ThePriceUnitNote_NamesTheIndicatorsInPriceUnits()
    {
        await Seed(40, i => 100m + i);
        var sut = Sut();

        var priced = await sut.GetTechnicalIndicators(
            "AAPL",
            "rsi(5), sma(5), mom(3), donchian(5)",
            startDate: Date(0),
            endDate: Date(40),
            maxResults: 1
        );
        var unpriced = await sut.GetTechnicalIndicators(
            "AAPL",
            "rsi(5), cmf(5)",
            startDate: Date(0),
            endDate: Date(40),
            maxResults: 1
        );

        priced.Should().Contain("_SMA, MOM and DC are in the stock's price units");
        unpriced.Should().NotContain("price units");
    }

    [Fact]
    public async Task GetTechnicalIndicators_WholeNumberColumnsAndRunningTotals_ReadAsSuch()
    {
        // Closes rise $10 a day on 1,000 shares: each day's force is $10,000, so its EMA reads 10,000 once warm.
        await Seed(80, i => 100m + 10 * i);

        var result = await Sut()
            .GetTechnicalIndicators(
                "AAPL",
                "force(2), obv, pvt",
                startDate: Date(60),
                endDate: Date(80),
                maxResults: 1
            );

        result.Should().Contain("| 10,000 |");
        result.Should().Contain($"OBV and PVT are running totals counted from {Date(60)}");
    }

    [Fact]
    public async Task GetTechnicalIndicators_TheMcpArgument_TakesAListOrOneString()
    {
        await Seed(30, i => 100m + i % 5);
        var sut = Sut();

        var fromList = await sut.GetTechnicalIndicators(
            "AAPL",
            JsonSerializer.SerializeToElement(new[] { "rsi(5)", "atr(5)" }),
            Date(0),
            Date(30)
        );
        var fromString = await sut.GetTechnicalIndicators(
            "AAPL",
            JsonSerializer.SerializeToElement("rsi(5), atr(5)"),
            Date(0),
            Date(30)
        );
        var fromNumber = await sut.GetTechnicalIndicators(
            "AAPL",
            JsonSerializer.SerializeToElement(5),
            Date(0),
            Date(30)
        );

        fromList.Should().Contain("| Date | Close | RSI(5) | ATR(5) |").And.Be(fromString);
        fromNumber.Should().StartWith("indicators must be a list of ids");
    }

    [Fact]
    public async Task GetTechnicalIndicators_ExplicitStartDate_WarmsUpOnEarlierHistory()
    {
        await Seed(30, i => 100m + i % 7);

        var result = await Sut()
            .GetTechnicalIndicators(
                "AAPL",
                "bbands(20), stoch",
                startDate: Date(25),
                endDate: Date(29)
            );

        result.Should().Contain($"| {Date(25)} |").And.NotContain($"| {Date(24)} |");
        result.Should().NotContain("| — |");
    }

    [Fact]
    public async Task GetTechnicalIndicators_NoEarlierHistory_MarksWarmupRowsWithADash()
    {
        await Seed(3, i => 101m + i);

        var result = await Sut()
            .GetTechnicalIndicators("AAPL", "atr(14)", startDate: Date(0), endDate: Date(3));

        result
            .Split('\n')
            .Where(line => line.StartsWith("| 2025-"))
            .Should()
            .OnlyContain(row => row.EndsWith("| — |"));
        result.Should().Contain("lacks enough earlier price history");
    }

    [Fact]
    public async Task GetTechnicalIndicators_NonPositiveMaxResults_StillRendersTheNewestRow()
    {
        await Seed(3, i => 101m + i);

        var result = await Sut()
            .GetTechnicalIndicators(
                "AAPL",
                "obv",
                startDate: Date(0),
                endDate: Date(3),
                maxResults: 0
            );

        result.Should().Contain($"| {Date(2)} |").And.NotContain($"| {Date(1)} |");
        result.Should().Contain("Showing the newest 1 of 3 records in the range");
    }

    [Fact]
    public async Task GetTechnicalIndicators_ASplitInsideTheWindow_LeavesOutValuesThatReachAcrossIt()
    {
        var stock = await Seed(20, i => i < 10 ? 200m : 100m);
        DbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    PriceSeriesTicker = null,
                    EffectiveDate = Start.AddDays(10),
                    Numerator = 2m,
                    Denominator = 1m,
                    Source = StockSplitSource.ChartFeed,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetTechnicalIndicators("AAPL", "sma(3)", startDate: Date(0), endDate: Date(20));

        // The window ending on day 12 starts on the split day; the one ending on day 11 reaches back across it.
        result.Should().Contain($"| {Date(12)} | 100.00 | 100.00 |");
        result.Should().Contain($"| {Date(11)} | 100.00 | — |");
        result.Should().Contain($"| {Date(5)} | 200.00 | — |");
        result.Should().Contain($"Values that reach back across the {Date(10)} split are left out");
    }

    [Fact]
    public async Task GetTechnicalIndicators_ADayStoredWithoutItsRange_LeavesOutTheValuesThatReadIt()
    {
        await Seed(20, i => 100m + i);
        var day = await DbContext
            .Set<EquityDailyStockPrice>()
            .SingleAsync(price => price.Date == Start.AddDays(10));
        (day.Open, day.High, day.Low) = (0m, 0m, 0m);
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetTechnicalIndicators(
                "AAPL",
                "sma(3), donchian(3)",
                startDate: Date(0),
                endDate: Date(20)
            );

        result.Should().Contain($"| {Date(9)} | 109.00 | 108.00 | 107.00 | 108.00 | 109.00 |");
        result.Should().Contain($"| {Date(10)} | 110.00 | 109.00 | — | — | — |");
        result.Should().Contain($"| {Date(12)} | 112.00 | 111.00 | — | — | — |");
        result.Should().Contain($"| {Date(13)} | 113.00 | 112.00 | 111.00 | 112.00 | 113.00 |");
        result.Should().Contain("_DC leaves out values that read a day without a published open");
    }

    // The judgment covers the closes: nothing says that the volumes before the split count the shares after it.
    [Theory]
    [InlineData("AAPL")]
    [InlineData("XTKS:6758")]
    public async Task GetTechnicalIndicators_ClosesJudgedToRunThroughTheSplit_KeepsPricesAcrossItAndCutsVolumes(
        string symbol
    )
    {
        var stock = await Seed(20, _ => 100m, tokyo: symbol != "AAPL");
        DbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    EquityListingId = stock.Presentation.Listing.Id,
                    PriceSeriesTicker = stock.Presentation.Listing.Ticker,
                    EffectiveDate = Start.AddDays(10),
                    Numerator = 2m,
                    Denominator = 1m,
                    Source = StockSplitSource.ChartFeed,
                    PriceHistoryEvidence = StockSplitPriceHistoryEvidence.Continuous,
                    PriceHistoryEvidenceFrom = Start,
                    PriceHistoryEvidenceTo = Start.AddDays(19),
                    PriceHistoryEvidenceTime = DateTime.UtcNow,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetTechnicalIndicators(
                symbol,
                "sma(3), rvol(3)",
                startDate: Date(0),
                endDate: Date(20)
            );

        // The relative volume of day 13 is the first whose three sessions before it all follow the split.
        result.Should().Contain($"| {Date(11)} | 100.00 | 100.00 | — |");
        result.Should().Contain($"| {Date(12)} | 100.00 | 100.00 | — |");
        result.Should().NotContain($"| {Date(13)} | 100.00 | 100.00 | — |");
        result.Should().Contain($"Values that read volume and reach back across the {Date(10)}");
        result.Should().NotContain("Values that reach back across the");
    }

    [Fact]
    public async Task GetTechnicalIndicators_UnderNonInvariantCulture_RendersEveryNumberInvariantly()
    {
        await Seed(30, i => 100m + i % 7 + 0.25m);

        var previous = CultureInfo.CurrentCulture;
        string result;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            result = await Sut()
                .GetTechnicalIndicators(
                    "AAPL",
                    "bbands, atr, stoch, rsi(5), macd(3,6,2)",
                    startDate: Date(0),
                    endDate: Date(30)
                );
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        var newest = result.Split('\n').First(line => line.StartsWith("| 2025-"));
        newest.Should().NotContain(",").And.Contain(".");
    }

    [Fact]
    public void ListTechnicalIndicators_ListsEveryCatalogueIdWithItsParameters()
    {
        var result = Sut().ListTechnicalIndicators();

        foreach (var id in new[] { "sma", "ema", "macd", "rsi", "stoch", "bbands", "atr", "obv" })
            result.Should().Contain($"| {id} |");
        result.Should().Contain("fastPeriod (2 to 100, default 12)");
    }

    private static string Date(int day) => Start.AddDays(day).ToString("yyyy-MM-dd");

    private async Task<EquityIssuer> Seed(
        int days,
        Func<int, decimal> close = null,
        bool tokyo = false
    )
    {
        EquityIssuer stock = tokyo
            ? Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "6758",
                Name: "Sony Group",
                MarketCountryCode: "JP",
                MarketIdentifierCode: "XTKS",
                IdentityState: EquityIdentityState.Verified,
                TradingCurrency: "JPY",
                QuoteUnitMultiplier: 1m
            )
            : Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "AAPL",
                Name: "Apple Inc",
                Cik: "0000320193"
            );
        if (tokyo)
            stock.Presentation.Listing.IdentitySourceUrl = "https://example.test/venue-directory";
        DbContext.Set<EquityIssuer>().Add(stock);
        for (var i = 0; i < days; i++)
        {
            var price = close?.Invoke(i) ?? 100m;
            DbContext
                .Set<EquityDailyStockPrice>()
                .Add(
                    new EquityDailyStockPrice
                    {
                        Listing = tokyo
                            ? stock.Presentation.Listing
                            : Equibles.TestSupport.NativeListingSeed.ForStock(
                                DbContext,
                                stock,
                                null
                            ),
                        Date = Start.AddDays(i),
                        Open = price,
                        High = price,
                        Low = price,
                        Close = price,
                        AdjustedClose = price,
                        Volume = 1_000,
                    }
                );
        }
        await DbContext.SaveChangesAsync();
        return stock;
    }
}
