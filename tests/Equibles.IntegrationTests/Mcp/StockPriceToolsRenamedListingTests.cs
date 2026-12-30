using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp.Contracts;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Contracts;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

// Another process renames the listing after the ticker was resolved and before the bars are read. The bars follow the
// listing, so the splits that divide them must too, whatever its ticker says by then.
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsRenamedListingTests : ParadeDbMcpTestBase
{
    private const string LatestPart =
        "| 2026-03-24* | 2026-03 | 1.46 | 1.52 | 1.08 | 1.10 | 630,000 | 2026-03-23 to 2026-03-24, part 2 of 2, from the 2026-03-23 split |";
    private const string WholeMonth =
        "| 2026-03-24 | 2026-03 | 1.10 | 1.52 | 0.0072 | 1.10 | 1,401,130,000 |";

    private static readonly DateOnly SplitDay = new(2026, 3, 23);

    public StockPriceToolsRenamedListingTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // The release hold is read between the two, so it stands for whatever runs there; it withholds nothing.
    private sealed class BetweenResolutionAndRead(Func<Task> action) : IDailyBarRelease
    {
        public async Task<DailyBarHold> GetHold(CancellationToken cancellationToken = default)
        {
            await action();
            return null;
        }
    }

    private sealed class RetiredSource(RetiredTickerMatch match) : IRetiredTickerSource
    {
        public Task<RetiredTickerMatch> Resolve(string ticker, RetiredTickerRead read) =>
            Task.FromResult(ticker == match.ReadTicker ? match : null);

        public Task<string> DescribeLiveOnlyMiss(string ticker, string what) =>
            Task.FromResult<string>(null);
    }

    // A context of its own, as each request has: nothing the seed tracked can stand in for a read.
    private async Task<string> Monthly(
        string ticker,
        Func<Task> meanwhile = null,
        RetiredTickerMatch retired = null
    )
    {
        await using var context = Fixture.CreateDbContext();
        return await new StockPriceTools(
            new EquityDailyStockPriceRepository(context),
            new EquityIssuerRepository(context),
            new StockSplitRepository(context),
            ErrorManager,
            NullLogger<StockPriceTools>(),
            meanwhile == null ? [] : [new BetweenResolutionAndRead(meanwhile)],
            retiredTickers: retired == null ? null : new RetiredSource(retired)
        ).GetStockPrices(ticker, "2026-03-01", "2026-04-30", interval: "monthly");
    }

    private Func<Task> Rename(
        EquityListing listing,
        string ticker,
        EquityListing reusedBy = null
    ) =>
        async () =>
        {
            await using var other = Fixture.CreateDbContext();
            await other
                .Set<EquityListing>()
                .Where(row => row.Id == listing.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Ticker, ticker));
            if (reusedBy != null)
                await other
                    .Set<EquityListing>()
                    .Where(row => row.Id == reusedBy.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.Ticker, "OLDT"));
        };

    private async Task<(EquityIssuer Issuer, EquityListing Listing, EquityListing Sibling)> Seed()
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OLDT",
            Name: "Example Inc",
            Cik: "0000000001",
            SecondaryTickers: ["SIBL"]
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        var listing = Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, issuer, "OLDT");
        var sibling = Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, issuer, "SIBL");
        foreach (
            var (day, open, high, low, close, volume) in new[]
            {
                (2, 1.1m, 1.2m, 0.9m, 1m, 500_000L),
                (20, 0.0082m, 0.0083m, 0.0072m, 0.0073m, 1_400_000_000L),
                (23, 1.46m, 1.52m, 1.31m, 1.46m, 260_000L),
                (24, 1.23m, 1.23m, 1.08m, 1.1m, 370_000L),
            }
        )
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    Listing = listing,
                    EquityListingId = listing.Id,
                    SourceTicker = "OLDT",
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
        return (issuer, listing, sibling);
    }

    private async Task AddSplit(
        EquityIssuer issuer,
        EquityListing listing,
        DateOnly day,
        string sourceTicker = null,
        bool applied = false
    )
    {
        DbContext.Add(
            new StockSplit
            {
                EquityIssuerId = issuer.Id,
                EquityListingId = listing?.Id,
                PriceSeriesTicker = sourceTicker ?? listing?.Ticker,
                EffectiveDate = day,
                Numerator = 1m,
                Denominator = 200m,
                Source = StockSplitSource.ChartFeed,
                PriceAdjustmentAppliedTime = applied
                    ? day.AddDays(2).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)
                    : null,
            }
        );
        await DbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task RenamedMeanwhile_TheListingsOwnSplitStillDividesTheMonth()
    {
        var (issuer, listing, _) = await Seed();
        await AddSplit(issuer, listing, SplitDay);

        (await Monthly("OLDT", Rename(listing, "NEWT"))).Should().Contain(LatestPart);
    }

    // The old ticker now names a sibling with a split of its own on another day of the month.
    [Fact]
    public async Task RenamedMeanwhileAndTheTickerReused_OnlyTheListingsOwnSplitDivides()
    {
        var (issuer, listing, sibling) = await Seed();
        await AddSplit(issuer, listing, SplitDay);
        await AddSplit(issuer, sibling, new DateOnly(2026, 3, 24));

        (await Monthly("OLDT", Rename(listing, "NEWT", reusedBy: sibling)))
            .Should()
            .Contain(LatestPart);
    }

    [Fact]
    public async Task RenamedMeanwhileAndTheTickerReused_ASplitOfTheNewHolderDividesNothing()
    {
        var (issuer, listing, sibling) = await Seed();
        await AddSplit(issuer, sibling, new DateOnly(2026, 3, 24));

        (await Monthly("OLDT", Rename(listing, "NEWT", reusedBy: sibling)))
            .Should()
            .Contain(WholeMonth);
    }

    [Fact]
    public async Task RenamedMeanwhile_AnAppliedSplitKeepsTheWholeMonth()
    {
        var (issuer, listing, _) = await Seed();
        await AddSplit(issuer, listing, SplitDay, applied: true);

        (await Monthly("OLDT", Rename(listing, "NEWT"))).Should().Contain(WholeMonth);
    }

    // A record without a listing is known only by the ticker it was captured under, which either spelling can be.
    [Theory]
    [InlineData("OLDT")]
    [InlineData("NEWT")]
    public async Task RenamedMeanwhile_AnUnattributedSplitUnderEitherTickerDividesTheMonth(
        string sourceTicker
    )
    {
        var (issuer, listing, _) = await Seed();
        await AddSplit(issuer, null, SplitDay, sourceTicker);

        (await Monthly("OLDT", Rename(listing, "NEWT"))).Should().Contain(LatestPart);
    }

    [Fact]
    public async Task NotRenamed_SplitsOfASiblingDivideNothing()
    {
        var (issuer, _, sibling) = await Seed();
        await AddSplit(issuer, sibling, SplitDay);
        await AddSplit(issuer, null, new DateOnly(2026, 3, 24), "SIBL");

        (await Monthly("OLDT")).Should().Contain(WholeMonth);
    }

    [Fact]
    public async Task RetiredTicker_RenamedMeanwhile_TheListingsOwnSplitStillDividesTheMonth()
    {
        var (issuer, listing, sibling) = await Seed();
        await AddSplit(issuer, listing, SplitDay);
        await AddSplit(issuer, sibling, new DateOnly(2026, 3, 24));
        var match = new RetiredTickerMatch(issuer, listing, "GONE", "_GONE now trades as OLDT._");

        var answer = await Monthly("GONE", Rename(listing, "NEWT", reusedBy: sibling), match);

        answer.Should().StartWith("_GONE now trades as OLDT._").And.Contain(LatestPart);
    }

    [Fact]
    public async Task RetiredTicker_AppliedSplitKeepsTheWholeMonth()
    {
        var (issuer, listing, _) = await Seed();
        await AddSplit(issuer, listing, SplitDay, applied: true);
        var match = new RetiredTickerMatch(issuer, listing, "GONE", "_GONE now trades as OLDT._");

        (await Monthly("GONE", Rename(listing, "NEWT"), match)).Should().Contain(WholeMonth);
    }
}
