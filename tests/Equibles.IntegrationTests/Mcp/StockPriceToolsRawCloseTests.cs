using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Captures;
using Equibles.Prices.Mcp.Contracts;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Contract: a registered <see cref="IDailyRawCloseSource"/> adds a Raw Close column to the daily table, asked once for
/// the exact listing and only the dates the answer shows (after the release hold and the row cap), with a dash where it
/// has no close. Aggregated, empty and held-only answers never ask it, and with nothing registered the table keeps its
/// columns.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsRawCloseTests : ParadeDbMcpTestBase
{
    private static readonly DateOnly Day1 = new(2026, 10, 7);
    private static readonly DateOnly Day2 = new(2026, 10, 8);
    private static readonly DateOnly Day3 = new(2026, 10, 9);
    private static readonly DateOnly Day4 = new(2026, 10, 12);

    public StockPriceToolsRawCloseTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private StockPriceTools Sut(
        IDailyRawCloseSource source,
        DailyBarHold hold = null,
        IRetiredTickerSource retired = null
    ) =>
        new(
            new EquityDailyStockPriceRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new Equibles.CorporateActions.Repositories.StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>(),
            hold == null ? [] : [new FixedRelease(hold)],
            retiredTickers: retired,
            rawCloses: source == null ? [] : [source]
        );

    // Answers from a fixed map and records every question, including dates nobody asked for, so a leak shows.
    private sealed class RecordingSource(Dictionary<DateOnly, decimal> closes)
        : IDailyRawCloseSource
    {
        public List<(Guid ListingId, IReadOnlyCollection<DateOnly> Dates)> Calls { get; } = [];

        public Task<IReadOnlyDictionary<DateOnly, decimal>> GetRawCloses(
            Guid listingId,
            IReadOnlyCollection<DateOnly> dates,
            CancellationToken cancellationToken = default
        )
        {
            Calls.Add((listingId, dates.ToList()));
            return Task.FromResult<IReadOnlyDictionary<DateOnly, decimal>>(closes);
        }
    }

    private sealed class FixedRelease(DailyBarHold hold) : IDailyBarRelease
    {
        public Task<DailyBarHold> GetHold(CancellationToken cancellationToken = default) =>
            Task.FromResult(hold);
    }

    private sealed class RetiredSource(RetiredTickerMatch match) : IRetiredTickerSource
    {
        public Task<RetiredTickerMatch> Resolve(string ticker, RetiredTickerRead read) =>
            Task.FromResult(ticker == match.ReadTicker ? match : null);

        public Task<string> DescribeLiveOnlyMiss(string ticker, string what) =>
            Task.FromResult<string>(null);
    }

    private async Task<(EquityIssuer Stock, EquityListing Listing, EquityListing Secondary)> Seed(
        string ticker,
        decimal adjustedOffset = 0m,
        string secondary = null,
        bool active = true
    )
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: ticker,
            Name: $"{ticker} Inc",
            Cik: ticker.PadLeft(10, '0'),
            SecondaryTickers: secondary == null ? [] : [secondary],
            Active: active
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        await DbContext.SaveChangesAsync();
        var listing = Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, stock, null);
        AddBars(listing, ticker, 100m, adjustedOffset);
        var secondaryListing =
            secondary == null
                ? null
                : Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, stock, secondary);
        if (secondaryListing != null)
            AddBars(secondaryListing, secondary, 10m, 0m);
        await DbContext.SaveChangesAsync();
        return (stock, listing, secondaryListing);
    }

    private void AddBars(
        EquityListing listing,
        string ticker,
        decimal basePrice,
        decimal adjustedOffset
    )
    {
        var day = 0;
        foreach (var date in new[] { Day1, Day2, Day3, Day4 })
        {
            var close = basePrice + day++;
            DbContext
                .Set<EquityDailyStockPrice>()
                .Add(
                    new EquityDailyStockPrice
                    {
                        Listing = listing,
                        SourceTicker = ticker,
                        Date = date,
                        Open = close,
                        High = close,
                        Low = close,
                        Close = close,
                        AdjustedClose = close + adjustedOffset,
                        Volume = 1_000,
                    }
                );
        }
    }

    [Fact]
    public async Task GetStockPrices_NoSourceRegistered_KeepsTheTableAndCapturesNoRawCloses()
    {
        await Seed("STD");
        using var scope = McpResultCapture.Begin();

        var result = await Sut(null).GetStockPrices("STD", "2026-10-01", "2026-10-31");

        result.Should().Contain("| Date | Open | High | Low | Close | Volume |");
        result.Should().NotContain("Raw Close");
        scope.Get<StockPriceHistoryCapture>().RawCloses.Should().BeNull();
    }

    [Fact]
    public async Task GetStockPrices_PlainLayout_AppendsRawCloseOldestFirstWithDashesAndSubCentPrecision()
    {
        var (_, listing, _) = await Seed("RAW");
        // Day3 has no close; the extra date and the non-positive value must never surface.
        var source = new RecordingSource(
            new Dictionary<DateOnly, decimal>
            {
                [Day1] = 517.6m,
                [Day2] = 0.0072m,
                [Day4] = 0m,
                [new DateOnly(2026, 10, 13)] = 999m,
            }
        );
        using var scope = McpResultCapture.Begin();

        var result = await Sut(source).GetStockPrices("RAW", "2026-10-01", "2026-10-31");

        result.Should().Contain("| Date | Open | High | Low | Close | Volume | Raw Close |");
        result.Should().Contain("|------|------|------|-----|-------|--------|-----------|");
        result
            .Should()
            .Contain("| 2026-10-07 | 100.00 | 100.00 | 100.00 | 100.00 | 1,000 | 517.60 |");
        result
            .Should()
            .Contain("| 2026-10-08 | 101.00 | 101.00 | 101.00 | 101.00 | 1,000 | 0.0072 |");
        result.Should().Contain("| 2026-10-09 | 102.00 | 102.00 | 102.00 | 102.00 | 1,000 | — |");
        result.Should().Contain("| 2026-10-12 | 103.00 | 103.00 | 103.00 | 103.00 | 1,000 | — |");
        result.Should().NotContain("999").And.NotContain("2026-10-13");
        result.IndexOf("2026-10-07").Should().BeLessThan(result.IndexOf("2026-10-12"));
        result.Should().Contain("_Raw Close is the recorded as-traded close");

        source.Calls.Should().ContainSingle();
        source.Calls[0].ListingId.Should().Be(listing.Id);
        source.Calls[0].Dates.Should().BeEquivalentTo([Day1, Day2, Day3, Day4]);

        var capture = scope.Get<StockPriceHistoryCapture>();
        capture
            .RawCloses.Should()
            .BeEquivalentTo(
                new Dictionary<DateOnly, decimal> { [Day1] = 517.6m, [Day2] = 0.0072m }
            );
        capture.Bars.Select(bar => bar.Close).Should().Equal(100m, 101m, 102m, 103m);
    }

    [Fact]
    public async Task GetStockPrices_AdjustedLayout_KeepsAdjCloseBeforeVolumeAndAppendsRawClose()
    {
        await Seed("ADJ", adjustedOffset: -1m);
        var source = new RecordingSource(new Dictionary<DateOnly, decimal> { [Day4] = 103.25m });

        var result = await Sut(source).GetStockPrices("ADJ", "2026-10-01", "2026-10-31");

        result
            .Should()
            .Contain("| Date | Open | High | Low | Close | Adj Close | Volume | Raw Close |");
        result
            .Should()
            .Contain("|------|------|------|-----|-------|-----------|--------|-----------|");
        result
            .Should()
            .Contain(
                "| 2026-10-12 | 103.00 | 103.00 | 103.00 | 103.00 | 102.00 | 1,000 | 103.25 |"
            );
        result
            .Should()
            .Contain("| 2026-10-07 | 100.00 | 100.00 | 100.00 | 100.00 | 99.00 | 1,000 | — |");
    }

    [Fact]
    public async Task GetStockPrices_RowCapAndReleaseHold_AskOnlyForTheShownDates()
    {
        await Seed("CAP");
        var source = new RecordingSource(
            new Dictionary<DateOnly, decimal>
            {
                [Day2] = 1m,
                [Day3] = 2m,
                [Day4] = 3m,
            }
        );
        var hold = new DailyBarHold(Day4, "_The 2026-10-12 session is released later._");

        var result = await Sut(source, hold)
            .GetStockPrices("CAP", "2026-10-01", "2026-10-31", maxResults: 2);

        source.Calls.Should().ContainSingle();
        source.Calls[0].Dates.Should().BeEquivalentTo([Day2, Day3]);
        result.Should().NotContain("| 2026-10-12 |").And.NotContain("| 3.00 |");
        result
            .Should()
            .Contain("| 2026-10-09 | 102.00 | 102.00 | 102.00 | 102.00 | 1,000 | 2.00 |");
    }

    [Fact]
    public async Task GetStockPrices_SecondaryListing_AsksWithItsOwnListing()
    {
        var (_, primary, secondary) = await Seed("BRK-B", secondary: "BRK-A");
        var source = new RecordingSource(new Dictionary<DateOnly, decimal> { [Day1] = 760_000m });

        var result = await Sut(source).GetStockPrices("BRK.A", "2026-10-01", "2026-10-31");

        source.Calls.Should().ContainSingle();
        source.Calls[0].ListingId.Should().Be(secondary.Id).And.NotBe(primary.Id);
        result
            .Should()
            .Contain("| 2026-10-07 | 10.00 | 10.00 | 10.00 | 10.00 | 1,000 | 760000.00 |");
    }

    [Fact]
    public async Task GetStockPrices_RetiredLine_AsksWithTheRetiredListing()
    {
        var (stock, listing, _) = await Seed("GONE", active: false);
        var source = new RecordingSource(new Dictionary<DateOnly, decimal> { [Day3] = 41.5m });
        var retired = new RetiredSource(
            new RetiredTickerMatch(stock, listing, "GONE", "Note: 'GONE' no longer trades.")
        );

        var result = await Sut(source, retired: retired)
            .GetStockPrices("GONE", "2026-10-01", "2026-10-31");

        result.Should().StartWith("Note: 'GONE' no longer trades.");
        source.Calls.Should().ContainSingle();
        source.Calls[0].ListingId.Should().Be(listing.Id);
        result
            .Should()
            .Contain("| 2026-10-09 | 102.00 | 102.00 | 102.00 | 102.00 | 1,000 | 41.50 |");
    }

    [Fact]
    public async Task GetStockPrices_NoCloseForAnyShownDay_StillShowsTheColumnWithDashes()
    {
        await Seed("NUL");
        var source = new RecordingSource([]);

        var result = await Sut(source).GetStockPrices("NUL", "2026-10-01", "2026-10-31");

        result.Should().Contain("| Volume | Raw Close |");
        result.Should().Contain("| 2026-10-07 | 100.00 | 100.00 | 100.00 | 100.00 | 1,000 | — |");
    }

    [Theory]
    [InlineData("weekly")]
    [InlineData("monthly")]
    public async Task GetStockPrices_AggregatedInterval_NeverAsksAndKeepsItsColumns(string interval)
    {
        await Seed("AGG");
        var source = new RecordingSource(new Dictionary<DateOnly, decimal> { [Day4] = 5m });
        using var scope = McpResultCapture.Begin();

        var result = await Sut(source)
            .GetStockPrices("AGG", "2026-10-01", "2026-10-31", interval: interval);

        source.Calls.Should().BeEmpty();
        result.Should().NotContain("Raw Close");
        scope.Get<StockPriceHistoryCapture>().RawCloses.Should().BeNull();
    }

    [Fact]
    public async Task GetStockPrices_EmptyOrHeldOnlyRange_NeverAsks()
    {
        await Seed("EMP");
        var source = new RecordingSource(new Dictionary<DateOnly, decimal> { [Day4] = 5m });
        var hold = new DailyBarHold(Day4, "_The 2026-10-12 session is released later._");

        var empty = await Sut(source).GetStockPrices("EMP", "2026-11-02", "2026-11-03");
        var heldOnly = await Sut(source, hold).GetStockPrices("EMP", "2026-10-12", "2026-10-12");

        source.Calls.Should().BeEmpty();
        empty.Should().NotContain("Raw Close");
        heldOnly.Should().NotContain("Raw Close");
    }
}
