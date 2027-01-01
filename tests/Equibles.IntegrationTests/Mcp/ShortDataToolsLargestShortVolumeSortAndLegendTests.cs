using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Mcp.Tools;
using Equibles.Finra.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp.Contracts;
using Equibles.Prices.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Cover for GetLargestShortVolume's additive levers and identification columns: the
/// shortPercent sort with the minTotalVolume liquidity floor, the Company column (obscure
/// leaders like RGBP gave the model nothing to identify the issuer with), and the
/// truncation signpost.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ShortDataToolsLargestShortVolumeSortAndLegendTests : ParadeDbMcpTestBase
{
    private ShortDataTools Sut(IListedProductNameSource productNames = null) =>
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
            NullLogger<ShortDataTools>(),
            productNameSource: productNames
        );

    public ShortDataToolsLargestShortVolumeSortAndLegendTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private static readonly DateOnly Day = new(2026, 4, 2);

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

    private void AddVolume(EquityIssuer stock, long shortVolume, long totalVolume) =>
        DbContext
            .Set<DailyShortVolume>()
            .Add(
                new DailyShortVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    Date = Day,
                    ShortVolume = shortVolume,
                    ShortExemptVolume = 0,
                    TotalVolume = totalVolume,
                    Market = "ALL",
                }
            );

    [Fact]
    public async Task LargestShortVolume_RowsCarryCompanyName()
    {
        AddVolume(AddStock("RGBP", "Regen BioPharma Inc"), 5_000_000, 8_000_000);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume();

        result.Should().Contain("| RGBP | Regen BioPharma Inc |");
    }

    private EquityIssuer AddFund(string ticker)
    {
        EquityIssuer fund = AddStock(ticker, "Shared Fund Trust");
        Equibles.TestSupport.EquityIssuerSeed.SetReferenceTickers(fund, [ticker]);
        return fund;
    }

    // A fund's issuer is the trust of many funds, so a row without a verified product name shows none.
    [Fact]
    public async Task LargestShortVolume_ReferenceLines_CarryTheVerifiedProductNameOrNone()
    {
        var named = AddFund("FUND");
        var blank = AddFund("BLNK");
        var unverified = AddFund("UNVR");
        var nextPage = AddFund("NEXT");
        AddVolume(AddStock("RGBP", "Regen BioPharma Inc"), 5_000_000, 8_000_000);
        AddVolume(named, 4_000_000, 8_000_000);
        AddVolume(blank, 3_000_000, 8_000_000);
        AddVolume(unverified, 2_000_000, 8_000_000);
        AddVolume(nextPage, 1_000_000, 8_000_000);
        await DbContext.SaveChangesAsync();
        var asked = new List<IReadOnlyCollection<Guid>>();
        var source = Substitute.For<IListedProductNameSource>();
        source
            .ResolveExchangeTraded(
                Arg.Do<IReadOnlyCollection<Guid>>(asked.Add),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new Dictionary<Guid, string>
                {
                    [named.Presentation.Listing.Id] = "Growth | Income ETF",
                    [blank.Presentation.Listing.Id] = " ",
                }
            );

        var result = await Sut(source).GetLargestShortVolume(maxResults: 4);

        result.Should().Contain("| RGBP | Regen BioPharma Inc |");
        result.Should().Contain("| FUND | Growth \\| Income ETF |");
        result.Should().Contain("| BLNK | - |");
        result.Should().Contain("| UNVR | - |");
        result.Should().NotContain("Shared Fund Trust");
        asked
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                new[] { named, blank, unverified }.Select(fund => fund.Presentation.Listing.Id)
            );
    }

    [Fact]
    public async Task LargestShortVolume_WithoutAProductNameSource_ReferenceLinesShowNoName()
    {
        AddVolume(AddFund("FUND"), 4_000_000, 8_000_000);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume();

        result.Should().Contain("| FUND | - |");
        result.Should().NotContain("Shared Fund Trust");
    }

    [Fact]
    public async Task LargestShortVolume_SortByShortPercent_RanksByIntensity()
    {
        // GME: 90% of a small tape; AMC: 45% of a big one. Percent sort must lead with GME
        // even though AMC's absolute short volume is larger.
        AddVolume(AddStock("GME", "GameStop Corp"), 900_000, 1_000_000);
        AddVolume(AddStock("AMC", "AMC Entertainment"), 9_000_000, 20_000_000);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume(sortBy: "shortPercent");

        result.IndexOf("GME").Should().BeLessThan(result.IndexOf("AMC"));
    }

    [Fact]
    public async Task LargestShortVolume_MinTotalVolume_DropsIlliquidNames()
    {
        AddVolume(AddStock("GME", "GameStop Corp"), 900_000, 1_000_000);
        AddVolume(AddStock("TINY", "Tiny Illiquid Corp"), 98, 100);
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetLargestShortVolume(sortBy: "shortPercent", minTotalVolume: 500_000);

        result.Should().Contain("GME");
        result.Should().NotContain("TINY");
    }

    [Fact]
    public async Task LargestShortVolume_TruncatedResults_AppendTruncationNote()
    {
        AddVolume(AddStock("GME", "GameStop Corp"), 5_000_000, 8_000_000);
        AddVolume(AddStock("AMC", "AMC Entertainment"), 9_000_000, 20_000_000);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume(maxResults: 1);

        result
            .Should()
            .Contain(
                "Showing results 1-1 of 2 - raise maxResults (max 500) or pass offset=1 to continue."
            );
    }

    [Fact]
    public async Task LargestShortVolume_OffsetPaging_TiedRowsSplitCleanlyAcrossPages()
    {
        // Four rows tied on short volume so only the ticker tiebreak orders them —
        // exactly where a partial order would repeat or skip rows between offset pages.
        AddVolume(AddStock("AAA", "Alpha Corp"), 5_000_000, 10_000_000);
        AddVolume(AddStock("BBB", "Bravo Corp"), 5_000_000, 10_000_000);
        AddVolume(AddStock("CCC", "Chase Corp"), 5_000_000, 10_000_000);
        AddVolume(AddStock("DDD", "Delta Corp"), 5_000_000, 10_000_000);
        await DbContext.SaveChangesAsync();

        var page1 = await Sut().GetLargestShortVolume(maxResults: 2);
        var page2 = await Sut().GetLargestShortVolume(maxResults: 2, offset: 2);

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
