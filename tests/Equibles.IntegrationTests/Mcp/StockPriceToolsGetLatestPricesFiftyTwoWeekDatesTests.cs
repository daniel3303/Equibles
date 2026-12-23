using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Contracts;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Contract: GetLatestClosingPrices dates its 52-week closing high and low with the latest
/// session that closed at each extreme, comparing stored closes before rounding, over exactly
/// the rows the extremes come from (positive close and volume, the year ending on the row's own
/// session, the split boundary, a held session excluded). An extreme 993.74 close beside a 318
/// close reads as a bad tick unless the session that set it is named.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsGetLatestPricesFiftyTwoWeekDatesTests : ParadeDbMcpTestBase
{
    public StockPriceToolsGetLatestPricesFiftyTwoWeekDatesTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private StockPriceTools Sut(DailyBarHold hold = null) =>
        new(
            new EquityDailyStockPriceRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new Equibles.CorporateActions.Repositories.StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>(),
            hold == null ? [] : [new FixedRelease(hold)]
        );

    private sealed class FixedRelease(DailyBarHold hold) : IDailyBarRelease
    {
        public Task<DailyBarHold> GetHold(CancellationToken cancellationToken = default) =>
            Task.FromResult(hold);
    }

    private async Task<EquityIssuer> Seed(
        string ticker,
        params (DateOnly Date, decimal Close, decimal High, long Volume)[] bars
    )
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: $"{ticker} Inc",
            Cik: ticker.PadLeft(10, '0')
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        await DbContext.SaveChangesAsync();
        var listing = Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, stock, null);
        DbContext
            .Set<EquityDailyStockPrice>()
            .AddRange(
                bars.Select(bar => new EquityDailyStockPrice
                {
                    Listing = listing,
                    Date = bar.Date,
                    Open = bar.Close,
                    High = bar.High,
                    Low = bar.Close,
                    Close = bar.Close,
                    AdjustedClose = bar.Close,
                    Volume = bar.Volume,
                })
            );
        await DbContext.SaveChangesAsync();
        return stock;
    }

    private static (DateOnly, decimal, decimal, long) Bar(
        int year,
        int month,
        int day,
        decimal close,
        decimal? high = null,
        long volume = 1_000_000
    ) => (new DateOnly(year, month, day), close, high ?? close, volume);

    private async Task SeedSplit(EquityIssuer stock, DateOnly date, bool certified)
    {
        DbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    EquityListingId = certified ? stock.Presentation.Listing.Id : null,
                    PriceSeriesTicker = certified ? stock.Presentation.Listing.Ticker : null,
                    EffectiveDate = date,
                    Numerator = 1m,
                    Denominator = 5m,
                    Source = StockSplitSource.ChartFeed,
                    PriceAdjustmentAppliedTime = certified
                        ? new DateTime(2026, 8, 6, 0, 0, 0, DateTimeKind.Utc)
                        : null,
                }
            );
        await DbContext.SaveChangesAsync();
    }

    // The recorded STRL year, kept to the bars that carry its facts: the first bar of the
    // year, the closing high of 2026-06-04 whose intraday high was 1,005.68, a later session
    // whose intraday high beat that close but whose close did not, the closing low of
    // 2026-11-05 next to a lower intraday low, and the last two sessions.
    [Fact]
    public async Task RecordedStrlYear_DatesTheClosingHighAndLowNotTheIntradayOnes()
    {
        await Seed(
            "STRL",
            Bar(2025, 12, 17, 300.12m),
            Bar(2026, 6, 3, 975.50m),
            Bar(2026, 6, 4, 993.74m, high: 1005.68m),
            Bar(2026, 6, 8, 960.10m, high: 999.90m),
            Bar(2026, 11, 5, 244.34m),
            Bar(2026, 11, 6, 251.20m, high: 251.20m),
            Bar(2026, 12, 16, 310.00m),
            Bar(2026, 12, 17, 318.27m)
        );

        var result = await Sut().GetLatestClosingPrices("STRL");

        result
            .Should()
            .Contain(
                "| STRL | 2026-12-17 | 318.27 | +8.27 | +2.67% | 1,000,000 | 993.74 | 244.34 | -67.97% | +30.26% | 2026-06-04 | 2026-11-05 |"
            );
        result.Should().NotContain("1,005.68").And.NotContain("1005.68");
    }

    [Fact]
    public async Task EqualClosingExtremes_DateTheLatestSession()
    {
        await Seed(
            "TIE",
            Bar(2026, 3, 2, 80m),
            Bar(2026, 3, 3, 120m),
            Bar(2026, 3, 4, 80m),
            Bar(2026, 3, 5, 120m),
            Bar(2026, 3, 6, 100m)
        );

        var result = await Sut().GetLatestClosingPrices("TIE");

        result
            .Should()
            .Contain("| 120.00\\* | 80.00\\* | -16.67% | +25.00% | 2026-03-05 | 2026-03-04 |");
    }

    // Two closes that print alike are not a tie: the stored values decide, so the earlier
    // session keeps the high it set by 0.003 and the later one the low it set by 0.003.
    [Fact]
    public async Task ClosesEqualOnlyAfterRounding_DateTheTrueExtreme()
    {
        await Seed(
            "RND",
            Bar(2026, 3, 2, 100.0040m),
            Bar(2026, 3, 3, 100.0010m),
            Bar(2026, 3, 4, 90.0040m),
            Bar(2026, 3, 5, 90.0010m),
            Bar(2026, 3, 6, 95m)
        );

        var result = await Sut().GetLatestClosingPrices("RND");

        result.Should().Contain("| 100.00\\* | 90.00\\* |");
        result.Should().Contain("| 2026-03-02 | 2026-03-05 |");
    }

    [Fact]
    public async Task FlatAndSingleBarRanges_GiveTheSameDateTwice()
    {
        await Seed("FLT", Bar(2026, 3, 2, 50m), Bar(2026, 3, 3, 50m), Bar(2026, 3, 4, 50m));
        await Seed("ONE", Bar(2026, 3, 4, 70m));

        var result = await Sut().GetLatestClosingPrices("FLT,ONE");

        result
            .Should()
            .Contain(
                "| FLT | 2026-03-04 | 50.00 | 0.00 | 0.00% | 1,000,000 | 50.00\\* | 50.00\\* | 0.00% | 0.00% | 2026-03-04 | 2026-03-04 |"
            );
        result
            .Should()
            .Contain(
                "| ONE | 2026-03-04 | 70.00 | — | — | 1,000,000 | 70.00\\* | 70.00\\* | 0.00% | 0.00% | 2026-03-04 | 2026-03-04 |"
            );
    }

    [Fact]
    public async Task UnknownAndEmptyTickers_KeepThePlaceholderInTheDateColumns()
    {
        DbContext
            .Set<EquityIssuer>()
            .Add(
                Equibles.TestSupport.EquityIssuerSeed.Create(
                    Ticker: "NOBAR",
                    Name: "No Bars Inc",
                    Cik: "0000000777"
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLatestClosingPrices("NOBAR,ZZZZ");

        result.Should().Contain("| NOBAR | — | No data | — | — | — | — | — | — | — | — | — |");
        result.Should().Contain("| ZZZZ | — | Not found | — | — | — | — | — | — | — | — | — |");
    }

    [Fact]
    public async Task ShortListing_DatesItsStarredRange()
    {
        await Seed("NEW", Bar(2026, 4, 1, 100m), Bar(2026, 4, 2, 130m), Bar(2026, 4, 6, 120m));

        var result = await Sut().GetLatestClosingPrices("NEW");

        result
            .Should()
            .Contain("| 130.00\\* | 100.00\\* | -7.69% | +20.00% | 2026-04-02 | 2026-04-01 |");
        result.Should().Contain("stored history shorter than 52");
    }

    [Fact]
    public async Task ZeroVolumeOutlier_NeverSetsAnExtremeOrItsDate()
    {
        await Seed(
            "ZVO",
            Bar(2026, 3, 2, 100m),
            Bar(2026, 3, 3, 999m, volume: 0),
            Bar(2026, 3, 4, 1m, volume: 0),
            Bar(2026, 3, 5, 110m),
            Bar(2026, 3, 6, 105m)
        );

        var result = await Sut().GetLatestClosingPrices("ZVO");

        result
            .Should()
            .Contain("| 110.00\\* | 100.00\\* | -4.55% | +5.00% | 2026-03-05 | 2026-03-02 |");
        result.Should().NotContain("2026-03-03").And.NotContain("999.00");
    }

    [Fact]
    public async Task HeldSessionSettingANewHigh_IsLeftOutOfTheRangeAndItsDates()
    {
        await Seed("HLD", Bar(2026, 7, 29, 100m), Bar(2026, 7, 30, 105m), Bar(2026, 7, 31, 120m));
        var hold = new DailyBarHold(
            new DateOnly(2026, 7, 31),
            "_The 2026-07-31 session is released later on this plan._"
        );

        var result = await Sut(hold).GetLatestClosingPrices("HLD");

        result
            .Should()
            .Contain(
                "| HLD | 2026-07-30 | 105.00 | +5.00 | +5.00% | 1,000,000 | 105.00\\* | 100.00\\* | 0.00% | +5.00% | 2026-07-30 | 2026-07-29 |"
            );
        result.Should().NotContain("120.00").And.NotContain("| 2026-07-31 |");
    }

    // A split the split history does not confirm restated starts the range at the split, so
    // the pre-split 120 close neither sets the high nor dates it.
    [Fact]
    public async Task SplitLimitedRange_DatesOnlyPostSplitSessions()
    {
        var stock = await Seed(
            "SPL",
            Bar(2026, 8, 3, 120m),
            Bar(2026, 8, 4, 20m),
            Bar(2026, 8, 10, 25m)
        );
        await SeedSplit(stock, new DateOnly(2026, 8, 4), certified: false);

        var result = await Sut().GetLatestClosingPrices("SPL");

        result
            .Should()
            .Contain("| 25.00\\* | 20.00\\* | 0.00% | +25.00% | 2026-08-10 | 2026-08-04 |");
        result.Should().Contain("latest recorded split");
    }

    [Fact]
    public async Task CertifiedSplitRange_DatesAPreSplitHigh()
    {
        var stock = await Seed(
            "CRT",
            Bar(2025, 8, 12, 22m),
            Bar(2026, 8, 3, 30m),
            Bar(2026, 8, 4, 20m),
            Bar(2026, 8, 10, 25m)
        );
        await SeedSplit(stock, new DateOnly(2026, 8, 4), certified: true);

        var result = await Sut().GetLatestClosingPrices("CRT");

        result.Should().Contain("| 30.00 | 20.00 | -16.67% | +25.00% | 2026-08-03 | 2026-08-04 |");
        result.Should().NotContain("latest recorded split");
    }

    // A stale symbol keeps its own year: its 500 high from July 2025 is inside the year ending
    // on its last session, though outside the year ending on the batch's newest session, and
    // the current symbol's 400 close from before its own year never counts.
    [Fact]
    public async Task TickersWithDifferentLatestSessions_AreEachAnchoredOnTheirOwn()
    {
        await Seed(
            "CUR",
            Bar(2025, 12, 1, 400m),
            Bar(2025, 12, 18, 200m),
            Bar(2026, 6, 1, 250m),
            Bar(2026, 12, 17, 220m)
        );
        await Seed(
            "OLD",
            Bar(2025, 6, 20, 900m),
            Bar(2025, 7, 1, 40m),
            Bar(2025, 7, 15, 500m),
            Bar(2026, 6, 30, 300m)
        );

        var result = await Sut().GetLatestClosingPrices("CUR,OLD");

        result
            .Should()
            .Contain(
                "| CUR | 2026-12-17 | 220.00 | — | — | 1,000,000 | 250.00 | 200.00 | -12.00% | +10.00% | 2026-06-01 | 2025-12-18 |"
            );
        result
            .Should()
            .Contain(
                "| OLD | 2026-06-30 | 300.00 | — | — | 1,000,000 | 500.00 | 40.00 | -40.00% | +650.00% | 2025-07-15 | 2025-07-01 |"
            );
    }
}
