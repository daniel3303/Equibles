using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsGetLatestClosingPricesCultureInvarianceTests : ParadeDbMcpTestBase
{
    private StockPriceTools Sut() =>
        new(
            new EquityDailyStockPriceRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new Equibles.CorporateActions.Repositories.StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>()
        );

    public StockPriceToolsGetLatestClosingPricesCultureInvarianceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // Contract (the repo-wide MCP rule, asserted by McpFormat and the dozens of
    // InvariantCulture call sites): LLM-facing markdown must render numbers the same
    // on every host locale. GetLatestClosingPrices renders its Close (:F2) and Volume (:N0)
    // cells with the culture-implicit specifiers, which honour the thread
    // CurrentCulture — so de-DE swaps the decimal point and thousand separator,
    // forking the response. Same bug class as the already-fixed GetStockPrices (#2628).
    [Fact]
    public async Task GetLatestClosingPrices_UnderNonInvariantCulture_RendersCloseAndVolumeCultureInvariantly()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc",
            Cik: "0000320193"
        );
        EquityDailyStockPrice price = new EquityDailyStockPrice
        {
            Listing = Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, stock, null),
            EquityListingId = Equibles
                .TestSupport.NativeListingSeed.ForStock(DbContext, stock, null)
                .Id,
            Date = new DateOnly(2026, 3, 15),
            Open = 149m,
            High = 151m,
            Low = 148m,
            Close = 150m,
            AdjustedClose = 150m,
            Volume = 1_234_567,
        };
        DbContext.Set<EquityDailyStockPrice>().Add(price);
        await DbContext.SaveChangesAsync();

        // Pin de-DE only for the rendering call; CurrentCulture flows through the
        // tool's await chain via ExecutionContext. Base class restores invariant.
        var previous = CultureInfo.CurrentCulture;
        string result;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            result = await Sut().GetLatestClosingPrices("AAPL");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        // Close (:F2, decimal point) and Volume (:N0, thousand comma) must render with
        // en-US separators on any host locale. de-DE would produce 150,00 and 1.234.567.
        result.Should().Contain("| 150.00 |");
        result.Should().Contain("| 1,234,567 |");
    }
}
