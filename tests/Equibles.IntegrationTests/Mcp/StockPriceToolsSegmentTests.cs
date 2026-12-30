using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;
using Equibles.Prices.Mcp.Captures;
using Equibles.Prices.Mcp.Contracts;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

// A month with a 1-for-200 consolidation whose stored history was never restated. Rolled up whole, it printed a
// sub-cent low under a dollar high and added two share counts together.
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsSegmentTests : ParadeDbMcpTestBase
{
    private const string LatestPart =
        "| 2026-03-24* | 2026-03 | 1.46 | 1.52 | 1.08 | 1.10 | 630,000 | 2026-03-23 to 2026-03-24, part 2 of 2, from the 2026-03-23 split |";
    private const string EarlierPart =
        "| 2026-03-20* | 2026-03 | 1.10 | 1.20 | 0.0072 | 0.0073 | 1,400,500,000 | 2026-03-02 to 2026-03-20, part 1 of 2, before the 2026-03-23 split |";
    private const string HoldNote = "_The 2026-03-23 session is released later on this plan._";

    private static readonly DateOnly SplitDay = new(2026, 3, 23);

    public StockPriceToolsSegmentTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private sealed class FixedRelease(DailyBarHold hold) : IDailyBarRelease
    {
        public Task<DailyBarHold> GetHold(CancellationToken cancellationToken = default) =>
            Task.FromResult(hold);
    }

    private StockPriceTools Sut(DailyBarHold hold = null) =>
        new(
            new EquityDailyStockPriceRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>(),
            hold == null ? [] : [new FixedRelease(hold)]
        );

    private Task<string> Monthly(
        string ticker,
        bool every = false,
        int maxResults = 260,
        DailyBarHold hold = null
    ) =>
        Sut(hold)
            .GetStockPrices(
                ticker,
                "2026-02-01",
                "2026-04-30",
                maxResults,
                "monthly",
                includeAllSegments: every
            );

    private async Task<EquityIssuer> Seed(string ticker = "CONS", bool london = false)
    {
        EquityIssuer issuer = london
            ? Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: ticker,
                Name: "Example plc",
                MarketCountryCode: "GB",
                MarketIdentifierCode: "XLON",
                IdentityState: EquityIdentityState.Verified,
                TradingCurrency: "GBP",
                QuoteUnitMultiplier: 0.01m
            )
            : Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: ticker,
                Name: "Example Inc",
                Cik: "0000000001"
            );
        var listing = issuer.Presentation.Listing;
        if (london)
            listing.IdentitySourceUrl = "https://example.test/venue-directory";
        DbContext.Add(issuer);
        foreach (
            var (date, open, high, low, close, volume) in new[]
            {
                (new DateOnly(2026, 2, 27), 1.2m, 1.3m, 1m, 1.1m, 400_000L),
                (new DateOnly(2026, 3, 2), 1.1m, 1.2m, 0.9m, 1m, 500_000L),
                (new DateOnly(2026, 3, 20), 0.0082m, 0.0083m, 0.0072m, 0.0073m, 1_400_000_000L),
                (SplitDay, 1.46m, 1.52m, 1.31m, 1.46m, 260_000L),
                (new DateOnly(2026, 3, 24), 1.23m, 1.23m, 1.08m, 1.1m, 370_000L),
            }
        )
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    Listing = listing,
                    EquityListingId = listing.Id,
                    Date = date,
                    Open = open,
                    High = high,
                    Low = low,
                    Close = close,
                    AdjustedClose = close,
                    Volume = volume,
                }
            );
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    private async Task<StockSplit> AddSplit(EquityIssuer issuer, EquityListing listing)
    {
        var split = new StockSplit
        {
            EquityIssuerId = issuer.Id,
            EquityListingId = listing?.Id,
            PriceSeriesTicker = listing?.Ticker,
            EffectiveDate = SplitDay,
            Numerator = 1m,
            Denominator = 200m,
            Source = StockSplitSource.ChartFeed,
        };
        DbContext.Add(split);
        await DbContext.SaveChangesAsync();
        return split;
    }

    [Fact]
    public async Task Monthly_UnconfirmedSplit_PrintsOnlyTheLatestPartAndSaysWhichSessions()
    {
        var issuer = await Seed();
        await AddSplit(issuer, issuer.Presentation.Listing);
        using var scope = McpResultCapture.Begin();

        var answer = await Monthly("CONS");

        answer.Should().Contain(LatestPart);
        answer
            .Should()
            .Contain("| 2026-02-27 | 2026-02 | 1.20 | 1.30 | 1.00 | 1.10 | 400,000 | — |");
        answer.Should().NotContain("0.0072").And.NotContain("1,401,130,000");
        answer.Should().Contain("call GetStockPrices with includeAllSegments true");
        var capture = scope.Get<StockPriceHistoryCapture>();
        capture.IncludesAllSegments.Should().BeFalse();
        capture.TotalInRange.Should().Be(2);
        capture
            .Bars[^1]
            .Segment.Should()
            .Be(
                new PriceBarSegment(
                    SplitDay,
                    2,
                    2,
                    new PriceBarBreak(SplitDay, PriceBarBreakKind.Split),
                    null
                )
            );
    }

    [Fact]
    public async Task Monthly_IncludeAllSegments_ListsEachPartOldestFirst()
    {
        var issuer = await Seed();
        await AddSplit(issuer, issuer.Presentation.Listing);
        using var scope = McpResultCapture.Begin();

        var answer = await Monthly("CONS", every: true);

        answer.Should().Contain(EarlierPart).And.Contain(LatestPart);
        answer
            .IndexOf(EarlierPart, StringComparison.Ordinal)
            .Should()
            .BeLessThan(answer.IndexOf(LatestPart, StringComparison.Ordinal));
        var capture = scope.Get<StockPriceHistoryCapture>();
        capture.IncludesAllSegments.Should().BeTrue();
        capture.TotalInRange.Should().Be(3);
    }

    // The limit cuts inside the month: the part left still says that it is one of two.
    [Fact]
    public async Task Monthly_LimitCutsInsideTheMonth_TheRemainingPartStillNamesItsPlace()
    {
        var issuer = await Seed();
        await AddSplit(issuer, issuer.Presentation.Listing);

        var answer = await Monthly("CONS", every: true, maxResults: 1);

        answer.Should().Contain(LatestPart).And.NotContain("| 2026-03-20*");
        answer.Should().Contain("Showing the newest 1 of 3 records");
    }

    [Fact]
    public async Task Monthly_AppliedSplit_KeepsTheWholeMonthAndTheUsualColumns()
    {
        var issuer = await Seed();
        var split = await AddSplit(issuer, issuer.Presentation.Listing);
        split.PriceAdjustmentAppliedTime = new DateTime(2026, 3, 25, 0, 0, 0, DateTimeKind.Utc);
        await DbContext.SaveChangesAsync();

        var answer = await Monthly("CONS", every: true);

        answer.Should().Contain("| 2026-03 | 1.10 | 1.52 | 0.0072 | 1.10 | 1,401,130,000 |");
        answer.Should().NotContain("Sessions Covered");
    }

    // The stored stamp is newer than the entity the context tracks, as after a restatement by another process.
    [Fact]
    public async Task Monthly_ReadsTheStampStoredNowNotTheTrackedOne()
    {
        var issuer = await Seed();
        await AddSplit(issuer, issuer.Presentation.Listing);
        await using (var other = Fixture.CreateDbContext())
        {
            var stored = other.Set<StockSplit>().Single();
            stored.PriceAdjustmentAppliedTime = new DateTime(
                2026,
                3,
                25,
                0,
                0,
                0,
                DateTimeKind.Utc
            );
            await other.SaveChangesAsync();
        }

        (await Monthly("CONS")).Should().NotContain("Sessions Covered");
    }

    [Fact]
    public async Task Monthly_SplitOfNoKnownListingDividesTheMonthAndOneOfAnotherListingDoesNot()
    {
        var issuer = await Seed();
        var other = Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, issuer, "CONSW");
        await DbContext.SaveChangesAsync();
        await AddSplit(issuer, other);
        (await Monthly("CONS")).Should().NotContain("Sessions Covered");

        await AddSplit(issuer, null);
        (await Monthly("CONS")).Should().Contain(LatestPart);
    }

    [Fact]
    public async Task Monthly_PenceListing_CutsInTheUnitItsPricesAreQuotedIn()
    {
        var issuer = await Seed("EXPL", london: true);
        await AddSplit(issuer, issuer.Presentation.Listing);

        var answer = await Monthly("XLON:EXPL", every: true);

        answer.Should().Contain("GBX (pence; 100 GBX = 1 GBP)");
        answer.Should().Contain(EarlierPart).And.Contain(LatestPart);
    }

    // With the split day withheld, every session the caller may read lies before it.
    [Fact]
    public async Task Monthly_SplitDayNotReleased_ShowsTheEarlierSessionsAsOneBasis()
    {
        var issuer = await Seed();
        await AddSplit(issuer, issuer.Presentation.Listing);

        var answer = await Monthly("CONS", hold: new DailyBarHold(SplitDay, HoldNote));

        answer
            .Should()
            .Contain("| 2026-03-20* | 2026-03 | 1.10 | 1.20 | 0.0072 | 0.0073 | 1,400,500,000 |");
        answer.Should().NotContain("Sessions Covered").And.NotContain("1.52");
        answer.TrimEnd().Should().EndWith(HoldNote);
    }

    [Fact]
    public async Task Daily_KeepsEverySessionOnBothSides()
    {
        var issuer = await Seed();
        await AddSplit(issuer, issuer.Presentation.Listing);

        var answer = await Sut()
            .GetStockPrices(
                "CONS",
                "2026-02-01",
                "2026-04-30",
                interval: "daily",
                includeAllSegments: true
            );

        answer
            .Should()
            .Contain("| 2026-03-20 | 0.0082 | 0.0083 | 0.0072 | 0.0073 | 1,400,000,000 |");
        answer.Should().Contain("| 2026-03-23 | 1.46 | 1.52 | 1.31 | 1.46 | 260,000 |");
        answer.Should().NotContain("Sessions Covered");
    }
}
