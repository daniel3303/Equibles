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

/// <summary>
/// Cover for GetShortInterestSnapshot's handling of FINRA's 999.99 days-to-cover cap. The
/// cap is a sentinel ("999.99 or more"), not a reading: in prod ~180 illiquid OTC rows tie
/// at it, so a plain days-to-cover-descending sort made the entire default response capped
/// noise (rendered as a fictitious "1000.0", in nondeterministic order). Contract: capped
/// rows render as the explicit sentinel, rank AFTER real readings, ties break
/// deterministically, and minAvgDailyVolume can drop illiquid names outright.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ShortDataToolsSnapshotSentinelTests : ParadeDbMcpTestBase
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

    public ShortDataToolsSnapshotSentinelTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private static readonly DateOnly Settlement = new(2026, 6, 30);

    private int _nextCik = 1;

    private EquityIssuer AddStock(string ticker, string name)
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: name,
            Cik: (_nextCik++).ToString("D10")
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        return stock;
    }

    private void AddShortInterest(
        EquityIssuer stock,
        decimal daysToCover,
        long position = 1_000_000,
        long avgDailyVolume = 100_000,
        long change = 0
    ) =>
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
                    SettlementDate = Settlement,
                    CurrentShortPosition = position,
                    ChangeInShortPosition = change,
                    AverageDailyVolume = avgDailyVolume,
                    DaysToCover = daysToCover,
                }
            );

    [Fact]
    public async Task Snapshot_CappedDaysToCover_RendersSentinelNotRoundedThousand()
    {
        EquityIssuer illiquid = AddStock("CODQL", "Compagnie OTC");
        AddShortInterest(illiquid, daysToCover: 999.99m, avgDailyVolume: 4);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot();

        // "F1" would round FINRA's 999.99 cap to a fictitious "1000.0" that exceeds the
        // source's own maximum and hides that the value is a sentinel.
        result.Should().Contain(">=999.99 (FINRA cap)");
        result.Should().NotContain("1000.0");
    }

    [Fact]
    public async Task Snapshot_CappedRows_RankAfterRealReadings()
    {
        EquityIssuer real = AddStock("GME", "GameStop Corp");
        AddShortInterest(real, daysToCover: 8.0m, avgDailyVolume: 5_000_000);
        EquityIssuer capped = AddStock("CODQL", "Compagnie OTC");
        AddShortInterest(capped, daysToCover: 999.99m, avgDailyVolume: 4);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot();

        // The cap sentinel is numerically the maximum but must NOT outrank genuine
        // readings — otherwise the default view is 100% illiquid capped names.
        result.IndexOf("GME").Should().BeLessThan(result.IndexOf("CODQL"));
    }

    [Fact]
    public async Task Snapshot_TiedCappedRows_OrderDeterministicallyByPositionThenTicker()
    {
        // Three rows tied at the cap: the ordering must be reproducible across calls
        // (position descending, then ticker) instead of Postgres' arbitrary tie order.
        AddShortInterest(AddStock("BBB", "Bravo Corp"), 999.99m, position: 500, avgDailyVolume: 2);
        AddShortInterest(AddStock("AAA", "Alpha Corp"), 999.99m, position: 500, avgDailyVolume: 2);
        AddShortInterest(AddStock("CCC", "Chase Corp"), 999.99m, position: 900, avgDailyVolume: 2);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot();

        // CCC leads on the larger position; AAA/BBB tie on position and break on ticker.
        result.IndexOf("CCC").Should().BeLessThan(result.IndexOf("AAA"));
        result.IndexOf("AAA").Should().BeLessThan(result.IndexOf("BBB"));
    }

    [Fact]
    public async Task Snapshot_MinAvgDailyVolume_DropsIlliquidNames()
    {
        EquityIssuer liquid = AddStock("GME", "GameStop Corp");
        AddShortInterest(liquid, daysToCover: 8.0m, avgDailyVolume: 5_000_000);
        EquityIssuer illiquid = AddStock("CODQL", "Compagnie OTC");
        AddShortInterest(illiquid, daysToCover: 999.99m, avgDailyVolume: 4);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot(minAvgDailyVolume: 100_000);

        result.Should().Contain("GME");
        result.Should().NotContain("CODQL");
    }

    [Fact]
    public async Task Snapshot_SortByShortPosition_RanksByPosition()
    {
        EquityIssuer small = AddStock("GME", "GameStop Corp");
        AddShortInterest(small, daysToCover: 9.0m, position: 1_000, avgDailyVolume: 100);
        EquityIssuer big = AddStock("AMC", "AMC Entertainment");
        AddShortInterest(big, daysToCover: 1.0m, position: 90_000_000, avgDailyVolume: 90_000_000);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot(sortBy: "shortPosition");

        // Under the position sort the big position leads even with the lower days-to-cover.
        result.IndexOf("AMC").Should().BeLessThan(result.IndexOf("GME"));
    }

    [Fact]
    public async Task Snapshot_TruncatedResults_AppendTruncationNote()
    {
        AddShortInterest(AddStock("AAA", "Alpha Corp"), 5.0m);
        AddShortInterest(AddStock("BBB", "Bravo Corp"), 4.0m);
        AddShortInterest(AddStock("CCC", "Chase Corp"), 3.0m);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot(maxResults: 2);

        result
            .Should()
            .Contain(
                "Showing results 1-2 of 3 - raise maxResults (max 500) or pass offset=2 to continue."
            );
    }

    [Fact]
    public async Task Snapshot_CompleteResults_HaveNoTruncationNote()
    {
        AddShortInterest(AddStock("AAA", "Alpha Corp"), 5.0m);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot();

        result.Should().NotContain("Showing results");
    }

    [Fact]
    public async Task Snapshot_OffsetPaging_TiedRowsSplitCleanlyAcrossPages()
    {
        // Four rows tied on every sort key so only the ticker tiebreak orders them —
        // exactly where a partial order would repeat or skip rows between offset pages.
        AddShortInterest(AddStock("AAA", "Alpha Corp"), 5.0m);
        AddShortInterest(AddStock("BBB", "Bravo Corp"), 5.0m);
        AddShortInterest(AddStock("CCC", "Chase Corp"), 5.0m);
        AddShortInterest(AddStock("DDD", "Delta Corp"), 5.0m);
        await DbContext.SaveChangesAsync();

        var page1 = await Sut().GetShortInterestSnapshot(maxResults: 2);
        var page2 = await Sut().GetShortInterestSnapshot(maxResults: 2, offset: 2);

        var tickers = new[] { "AAA", "BBB", "CCC", "DDD" };
        var onPage1 = tickers.Where(t => page1.Contains(t)).ToList();
        var onPage2 = tickers.Where(t => page2.Contains(t)).ToList();
        onPage1.Should().HaveCount(2);
        onPage2.Should().HaveCount(2);
        onPage1.Intersect(onPage2).Should().BeEmpty();
        onPage1.Concat(onPage2).Should().BeEquivalentTo(tickers);
        page2.Should().Contain("Showing results 3-4 of 4 (the last page).");
    }
}
