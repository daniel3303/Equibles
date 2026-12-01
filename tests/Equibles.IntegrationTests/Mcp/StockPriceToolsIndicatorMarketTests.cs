using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Prices.Mcp.Captures;
using Equibles.Prices.Mcp.Contracts;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Equibles.Prices.Repositories.Technicals;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Pins GetTechnicalIndicators over a market a deployment registers besides stocks: a coin priced below a cent and
/// traded in fractions keeps its digits, a market without volume refuses the indicators that read it, and a stock
/// miss names the markets.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsIndicatorMarketTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly Start = new(2025, 1, 6);

    public StockPriceToolsIndicatorMarketTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private StockPriceTools Sut() =>
        new(
            new EquityDailyStockPriceRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new Equibles.CorporateActions.Repositories.StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>(),
            markets:
            [
                new FakeMarket("crypto", "a coin such as TEST, in US dollars", servesVolume: true),
                new FakeMarket(
                    "forex",
                    "a currency pair such as EUR/USD",
                    servesVolume: false,
                    "fx",
                    "currency"
                ),
            ]
        );

    [Fact]
    public async Task GetTechnicalIndicators_ASubCentCoin_PrintsItsValuesInFull()
    {
        using var scope = McpResultCapture.Begin();

        var result = await Sut()
            .GetTechnicalIndicators(
                "TEST",
                "sma(5), obv",
                startDate: Date(0),
                endDate: Date(39),
                maxResults: 1,
                market: "crypto"
            );

        result
            .Should()
            .Contain("Technical indicators for TEST in US dollars, UTC days: SMA(5), OBV");
        // The closes rise by a millionth a day, so SMA(5) trails the close by two millionths, and OBV adds every
        // day's fractional volume from the range's first day.
        result.Should().Contain($"| {Date(39)} | 0.000139 | 0.000137 | 682.5 |");
        result.Should().Contain("_SMA is in US dollars._");
        result.Should().Contain("_OBV counts volume in TEST._");
        result.Should().Contain("_One exchange's trades._");
        var capture = scope.Get<StockIndicatorCapture>();
        capture.Listing.Should().BeNull();
        capture.Market.Symbol.Should().Be("TEST");
        capture.Market.Volumes.Should().Equal(22.25m);
        capture.Indicators.Select(series => series.ExtraDecimals[0]).Should().Equal(6, 2);
    }

    [Fact]
    public async Task GetTechnicalIndicators_AMarketWithoutVolume_RefusesTheIndicatorsThatReadIt()
    {
        var result = await Sut()
            .GetTechnicalIndicators("EUR/USD", "rsi, obv, vwma", market: "forex");

        result
            .Should()
            .StartWith(
                "obv and vwma read traded volume, which the forex market does not serve; ask without them."
            );
    }

    // A market answers to its other names too, in any case, and the answer and its capture carry the market's own name.
    [Theory]
    [InlineData("fx")]
    [InlineData(" Currency ")]
    public async Task GetTechnicalIndicators_AMarketsOtherName_ReadsThatMarket(string market)
    {
        using var scope = McpResultCapture.Begin();

        var result = await Sut()
            .GetTechnicalIndicators("EUR/USD", "sma(5)", startDate: Date(0), market: market);

        result
            .Should()
            .StartWith("Technical indicators for EUR/USD in US dollars, UTC days: SMA(5)");
        scope.Get<StockIndicatorCapture>().Market.Market.Should().Be("forex");
    }

    [Fact]
    public async Task GetTechnicalIndicators_AnUnknownMarket_NamesTheMarketsRead()
    {
        var result = await Sut().GetTechnicalIndicators("TEST", "rsi", market: "bonds");

        result
            .Should()
            .Be("Unknown market 'bonds'. This server reads stock (default), crypto and forex.");
    }

    [Fact]
    public async Task GetTechnicalIndicators_AStockMiss_NamesTheOtherMarkets()
    {
        var result = await Sut().GetTechnicalIndicators("ZZZZ", "rsi");

        result
            .Should()
            .Be(
                "Stock 'ZZZZ' not found. For crypto (a coin such as TEST, in US dollars) or forex (a currency pair such as EUR/USD), pass market."
            );
    }

    [Fact]
    public void ListTechnicalIndicators_NamesTheOtherMarketsAndWhatEachServes()
    {
        var result = Sut().ListTechnicalIndicators();

        result
            .Should()
            .Contain(
                "GetTechnicalIndicators reads crypto (a coin such as TEST, in US dollars) or forex (a currency pair such as EUR/USD): pass market. The forex market serves no indicator that reads volume (vwma, obv,"
            );
    }

    private static string Date(int day) => Start.AddDays(day).ToString("yyyy-MM-dd");

    // Forty UTC days of a coin that rises a millionth of a dollar a day on a quarter more of it traded each day.
    private sealed class FakeMarket(
        string name,
        string description,
        bool servesVolume,
        params string[] aliases
    ) : ITechnicalIndicatorMarket
    {
        private static readonly List<TechnicalIndicatorBar> Days = Enumerable
            .Range(0, 40)
            .Select(i =>
            {
                var close = 0.0001m + i * 0.000001m;
                return new TechnicalIndicatorBar(
                    Start.AddDays(i),
                    close,
                    close + 0.000002m,
                    close - 0.000002m,
                    close,
                    12.5m + i * 0.25m
                );
            })
            .ToList();

        public string Name => name;

        public IReadOnlyList<string> Aliases => aliases;

        public string Description => description;

        public bool ServesVolume => servesVolume;

        public Task<TechnicalIndicatorMarketRead> Read(
            string symbol,
            DateOnly start,
            DateOnly end,
            int warmupBars,
            CancellationToken cancellationToken = default
        )
        {
            var before = Days.Where(day => day.Date < start).TakeLast(warmupBars).ToList();
            var range = Days.Where(day => day.Date >= start && day.Date <= end).ToList();
            return Task.FromResult(
                new TechnicalIndicatorMarketRead
                {
                    Symbol = symbol,
                    Title = $"{symbol} in US dollars, UTC days",
                    Bars = [.. before, .. range],
                    RenderFrom = before.Count,
                    Traits = new TechnicalIndicatorSeriesTraits(
                        PriceDecimals: 8,
                        VolumeDecimals: 2,
                        SessionsPerYear: 365
                    ),
                    PriceUnit = "US dollars",
                    VolumeUnit = symbol,
                    Notes = ["One exchange's trades."],
                }
            );
        }
    }
}
