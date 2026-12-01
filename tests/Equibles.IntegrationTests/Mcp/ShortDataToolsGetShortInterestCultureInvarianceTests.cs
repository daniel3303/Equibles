using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Mcp.Tools;
using Equibles.Finra.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class ShortDataToolsGetShortInterestCultureInvarianceTests : ParadeDbMcpTestBase
{
    private ShortDataTools Sut() =>
        new(
            new DailyShortVolumeRepository(DbContext),
            new ShortInterestRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new ShortSqueezeScoreManager(
                new ShortInterestRepository(DbContext),
                new DailyShortVolumeRepository(DbContext),
                new EquityIssuerRepository(DbContext),
                new StockSplitRepository(DbContext),
                new FailToDeliverRepository(DbContext),
                new EquityDailyStockPriceRepository(DbContext),
                []
            ),
            new StockSplitRepository(DbContext),
            new MemoryCache(new MemoryCacheOptions()),
            estimateSources: [],
            ErrorManager,
            NullLogger<ShortDataTools>()
        );

    public ShortDataToolsGetShortInterestCultureInvarianceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // The "Short Position" cell renders {r.CurrentShortPosition:N0} with the
    // culture-implicit specifier, which honours the thread CurrentCulture. The
    // established repo contract (FormatSignedChange in this same file, and the
    // dozens of InvariantCulture call sites across the MCP tools commenting
    // "MCP markdown must not fork the separators by host locale") is that the
    // LLM-facing markdown renders byte-identically regardless of host locale.
    // de-DE swaps the thousand separator (1,234,567 → 1.234.567), forking the
    // response — same bug class as the fixed Holdings RenderTopHoldersTable (#2628).
    [Fact]
    public async Task GetShortInterest_UnderNonInvariantCulture_RendersShortPositionCultureInvariantly()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "GME",
            Name: "GameStop Corp",
            Cik: "0001326380"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<ShortInterest>()
            .Add(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2026, 3, 15),
                    CurrentShortPosition = 1_234_567,
                    PreviousShortPosition = 1_234_567,
                    ChangeInShortPosition = 0,
                    AverageDailyVolume = 100_000,
                    DaysToCover = 12.3m,
                }
            );
        await DbContext.SaveChangesAsync();

        // Pin de-DE only for the rendering call; CurrentCulture flows through the
        // tool's await chain via ExecutionContext. Base class restores invariant.
        var previous = CultureInfo.CurrentCulture;
        string result;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            result = await Sut()
                .GetShortInterest("GME", startDate: "2026-01-01", endDate: "2026-04-30");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        // Every numeric cell must render with en-US separators on any host locale:
        // Short Position (bare :N0), Avg Daily Volume (OrDash "N0"), Days to Cover
        // (OrDash "F1"). de-DE would produce 1.234.567 / 100.000 / 12,3.
        result.Should().Contain("| 1,234,567 |");
        result.Should().Contain("| 100,000 |");
        result.Should().Contain("| 12.3 |");
    }
}
