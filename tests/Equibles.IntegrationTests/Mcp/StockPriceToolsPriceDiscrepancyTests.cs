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
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

// A week whose Friday opens a new price level that no split explains. Only a host that confirmed it can say so.
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsPriceDiscrepancyTests : ParadeDbMcpTestBase
{
    private const string WholeWeek =
        "| 2026-03-13 | 2026-03-09 | 3.50 | 23.00 | 3.00 | 22.70 | 72,700 |";
    private const string LatestPart =
        "| 2026-03-13* | 2026-03-09 | 21.80 | 23.00 | 21.50 | 22.70 | 2,700 | 2026-03-13 to 2026-03-13, part 2 of 2, from the 2026-03-13 price discrepancy |";
    private const string EarlierPart =
        "| 2026-03-11* | 2026-03-09 | 3.50 | 3.60 | 3.00 | 3.20 | 70,000 | 2026-03-09 to 2026-03-11, part 1 of 2, before the 2026-03-13 price discrepancy |";

    private static readonly DateOnly Opens = new(2026, 3, 13);

    public StockPriceToolsPriceDiscrepancyTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private sealed class FixedSource(DbContext context, params DateOnly[] days)
        : IPriceDiscrepancySource
    {
        public List<(Guid ListingId, List<DateOnly> Bars, bool SameSnapshot)> Calls { get; } = [];

        public Task<IReadOnlyCollection<DateOnly>> GetPriceDiscrepancies(
            Guid listingId,
            IReadOnlyList<EquityDailyStockPrice> bars,
            CancellationToken cancellationToken = default
        )
        {
            Calls.Add(
                (
                    listingId,
                    bars.Select(bar => bar.Date).ToList(),
                    context.Database.CurrentTransaction != null
                )
            );
            return Task.FromResult<IReadOnlyCollection<DateOnly>>(days);
        }
    }

    private sealed class FixedRelease(DailyBarHold hold) : IDailyBarRelease
    {
        public Task<DailyBarHold> GetHold(CancellationToken cancellationToken = default) =>
            Task.FromResult(hold);
    }

    private Task<string> Weekly(
        IPriceDiscrepancySource source,
        string ticker = "STEP",
        bool every = false,
        string interval = "weekly",
        DailyBarHold hold = null,
        string start = "2026-03-09"
    ) =>
        new StockPriceTools(
            new EquityDailyStockPriceRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>(),
            hold == null ? [] : [new FixedRelease(hold)],
            priceDiscrepancies: source == null ? [] : [source]
        ).GetStockPrices(
            ticker,
            start,
            "2026-03-13",
            interval: interval,
            includeAllSegments: every
        );

    private async Task<EquityListing> Seed(bool london = false)
    {
        EquityIssuer issuer = london
            ? Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "STEP",
                Name: "Example plc",
                MarketCountryCode: "GB",
                MarketIdentifierCode: "XLON",
                IdentityState: EquityIdentityState.Verified,
                TradingCurrency: "GBP",
                QuoteUnitMultiplier: 1m
            )
            : Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "STEP",
                Name: "Example Inc",
                Cik: "0000000001"
            );
        var listing = issuer.Presentation.Listing;
        if (london)
            listing.IdentitySourceUrl = "https://example.test/venue-directory";
        DbContext.Add(issuer);
        foreach (
            var (day, open, high, low, close, volume) in new[]
            {
                (9, 3.5m, 3.6m, 3.4m, 3.5m, 30_000L),
                (11, 3.3m, 3.3m, 3m, 3.2m, 40_000L),
                // Carried forward without trades, so no answer counts it as a session.
                (12, 3.2m, 3.2m, 3.2m, 3.2m, 0L),
                (13, 21.8m, 23m, 21.5m, 22.7m, 2_700L),
            }
        )
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    Listing = listing,
                    EquityListingId = listing.Id,
                    Date = new DateOnly(2026, 3, day),
                    Open = open,
                    High = high,
                    Low = low,
                    Close = close,
                    AdjustedClose = close,
                    Volume = volume,
                }
            );
        await DbContext.SaveChangesAsync();
        return listing;
    }

    [Fact]
    public async Task Weekly_NoSourceRegistered_RollsTheWholeWeekUp()
    {
        await Seed();

        (await Weekly(null)).Should().Contain(WholeWeek).And.NotContain("Sessions Covered");
    }

    [Fact]
    public async Task Weekly_ConfirmedDiscrepancy_PrintsTheLatestPartAndNeverCallsItASplit()
    {
        var listing = await Seed();
        var source = new FixedSource(DbContext, Opens);
        using var scope = McpResultCapture.Begin();

        var answer = await Weekly(source);

        answer.Should().Contain(LatestPart).And.NotContain("3.60");
        answer.Should().Contain("no split is recorded for it");
        answer.Should().NotContain("a split named there");
        scope
            .Get<StockPriceHistoryCapture>()
            .Bars.Single()
            .Segment.PrecedingBreak.Should()
            .Be(new PriceBarBreak(Opens, PriceBarBreakKind.PriceDiscrepancy));
        // The source sees exactly the traded bars rolled up, oldest first, inside their snapshot.
        var call = source.Calls.Should().ContainSingle().Which;
        call.ListingId.Should().Be(listing.Id);
        call.Bars.Should().Equal(new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 11), Opens);
        call.SameSnapshot.Should().BeTrue();
    }

    [Fact]
    public async Task Weekly_IncludeAllSegments_ListsBothParts()
    {
        await Seed();

        (await Weekly(new FixedSource(DbContext, Opens), every: true))
            .Should()
            .Contain(EarlierPart)
            .And.Contain(LatestPart);
    }

    [Fact]
    public async Task Weekly_SplitBetweenTheSameSessions_IsTheOnlyBreakNamed()
    {
        var listing = await Seed();
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = listing.Security.EquityIssuerId,
                EquityListingId = listing.Id,
                PriceSeriesTicker = listing.Ticker,
                EffectiveDate = new DateOnly(2026, 3, 12),
                Numerator = 1m,
                Denominator = 7m,
                Source = StockSplitSource.ChartFeed,
            }
        );
        await DbContext.SaveChangesAsync();

        var answer = await Weekly(new FixedSource(DbContext, Opens), every: true);

        answer.Should().Contain("part 2 of 2, from the 2026-03-12 split |");
        answer.Should().Contain("part 1 of 2, before the 2026-03-12 split |");
        answer.Should().NotContain("2026-03-13 price discrepancy");
    }

    // The first bar has no session before it here, and the untraded day is no bar at all.
    [Theory]
    [InlineData(9)]
    [InlineData(12)]
    public async Task Weekly_ADateThatOpensNoLaterBar_DividesNothing(int day)
    {
        await Seed();

        (await Weekly(new FixedSource(DbContext, new DateOnly(2026, 3, day))))
            .Should()
            .Contain(WholeWeek);
    }

    [Fact]
    public async Task Weekly_SessionNotReleased_IsNeitherShownToTheSourceNorDividesTheWeek()
    {
        await Seed();
        var source = new FixedSource(DbContext, Opens);

        var answer = await Weekly(source, hold: new DailyBarHold(Opens, "_Released later._"));

        source.Calls.Single().Bars.Should().NotContain(Opens);
        answer.Should().Contain("| 70,000 |").And.NotContain("Sessions Covered");
    }

    [Fact]
    public async Task TheSource_IsNotAskedAboutDailyBarsOrASingleSession()
    {
        await Seed();
        var source = new FixedSource(DbContext, Opens);

        await Weekly(source, interval: "daily", every: true);
        await Weekly(source, start: "2026-03-13");

        source.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Weekly_AListingAbroad_KeepsItsWholeWeek()
    {
        await Seed(london: true);
        var source = new FixedSource(DbContext, Opens);

        (await Weekly(source, "XLON:STEP")).Should().Contain(WholeWeek);

        source.Calls.Should().BeEmpty();
    }
}
