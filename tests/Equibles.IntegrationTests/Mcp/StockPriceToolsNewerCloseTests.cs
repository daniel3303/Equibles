using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Mcp.Contracts;
using Equibles.Prices.Mcp.Tools;
using Equibles.Prices.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// Contract: a registered <see cref="INewerCloseSource"/> adds a close-only table to the latest-close answer for venue
/// listings, never one the caller's hold withholds or the stored bars already cover. The bar's own row and price history
/// stay as they are, and with nothing registered the answer does not change.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class StockPriceToolsNewerCloseTests : ParadeDbMcpTestBase
{
    private const string Heading = "Newer closes (close only";
    private static readonly DateOnly BarDay = new(2026, 4, 8);
    private static readonly DateOnly NextDay = new(2026, 4, 9);

    public StockPriceToolsNewerCloseTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private StockPriceTools Sut(
        INewerCloseSource source,
        DailyBarHold hold = null,
        ICloseSessionGapSource closeGaps = null
    ) =>
        new(
            new EquityDailyStockPriceRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new Equibles.CorporateActions.Repositories.StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<StockPriceTools>(),
            hold == null ? [] : [new FixedRelease(hold)],
            newerCloses: source == null ? [] : [source],
            closeGaps: closeGaps == null ? [] : [closeGaps]
        );

    private sealed class FixedRelease(DailyBarHold hold) : IDailyBarRelease
    {
        public Task<DailyBarHold> GetHold(CancellationToken cancellationToken = default) =>
            Task.FromResult(hold);
    }

    // Returns its close whatever the hold, so the tool's own guard is what the tests see.
    private sealed class FixedSource(NewerClose close) : INewerCloseSource
    {
        public List<(IReadOnlyCollection<Guid> ListingIds, DailyBarHold Hold)> Calls { get; } = [];

        public Task<IReadOnlyDictionary<Guid, NewerClose>> GetNewerCloses(
            IReadOnlyCollection<Guid> listingIds,
            DailyBarHold hold,
            CancellationToken cancellationToken = default
        )
        {
            Calls.Add((listingIds, hold));
            return Task.FromResult<IReadOnlyDictionary<Guid, NewerClose>>(
                listingIds.ToDictionary(id => id, _ => close)
            );
        }
    }

    private sealed class FailingSource(Exception failure) : INewerCloseSource
    {
        public Task<IReadOnlyDictionary<Guid, NewerClose>> GetNewerCloses(
            IReadOnlyCollection<Guid> listingIds,
            DailyBarHold hold,
            CancellationToken cancellationToken = default
        ) => throw failure;
    }

    private sealed class FixedGapSource(DateOnly missing) : ICloseSessionGapSource
    {
        public List<LatestCloseSessions> Listings { get; } = [];

        public Task<IReadOnlyDictionary<Guid, DateOnly>> GetMissingSessions(
            IReadOnlyCollection<LatestCloseSessions> listings,
            DailyBarHold hold,
            CancellationToken cancellationToken = default
        )
        {
            Listings.AddRange(listings);
            return Task.FromResult<IReadOnlyDictionary<Guid, DateOnly>>(
                listings.ToDictionary(listing => listing.ListingId, _ => missing)
            );
        }
    }

    private async Task<Guid> Seed(long volume = 1_000)
    {
        EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ABCD",
            Name: "Example plc",
            MarketCountryCode: "GB",
            MarketIdentifierCode: "XLON",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "GBP",
            QuoteUnitMultiplier: 1m
        );
        var listing = issuer.Presentation.Listing;
        listing.IdentitySourceUrl = "https://example.test/venue-directory";
        DbContext.Add(issuer);
        foreach (var (date, close) in new[] { (BarDay.AddDays(-1), 440m), (BarDay, 450m) })
            DbContext.Add(
                new EquityDailyStockPrice
                {
                    Listing = listing,
                    EquityListingId = listing.Id,
                    Date = date,
                    Open = close,
                    High = close,
                    Low = close,
                    Close = close,
                    AdjustedClose = close,
                    Volume = volume,
                }
            );
        await DbContext.SaveChangesAsync();
        return listing.Id;
    }

    [Fact]
    public async Task ANewerCloseIsStatedApartFromTheUnchangedBarRow()
    {
        var listingId = await Seed();
        var before = await Sut(null).GetLatestClosingPrices(["XLON:ABCD"]);
        var source = new FixedSource(new NewerClose(NextDay, 460m, 450m));

        var after = await Sut(source).GetLatestClosingPrices(["XLON:ABCD"]);

        before.Should().NotContain(Heading);
        after
            .Should()
            .Contain(Heading)
            .And.Contain("open, high, low and volume are not available yet");
        after.Should().Contain("| XLON:ABCD | 2026-04-09 | 460.00 | +10.00 | +2.22% |");
        after.Should().Contain(before.Split('\n').Single(line => line.StartsWith("| XLON:ABCD")));
        source.Calls.Should().ContainSingle().Which.ListingIds.Should().Equal(listingId);
        (await Sut(source).GetStockPrices("XLON:ABCD", "2026-04-01", "2026-04-30"))
            .Should()
            .NotContain("2026-04-09");
    }

    [Fact]
    public async Task AReportedMissingSessionWithholdsTheMoveAndKeepsTheCloseDate()
    {
        var listingId = await Seed();
        var source = new FixedGapSource(NextDay);

        var answer = await Sut(null, closeGaps: source).GetLatestClosingPrices(["XLON:ABCD"]);

        answer.Should().Contain("| XLON:ABCD | 2026-04-08 | 450.00 | — | — |");
        answer.Should().Contain("Sessions with no verified close: XLON:ABCD on 2026-04-09.");
        source
            .Listings.Should()
            .Equal(new LatestCloseSessions(listingId, "XLON", BarDay, BarDay.AddDays(-1)));
    }

    [Fact]
    public async Task AHeldSessionDoesNotAppearAsAMissingClose()
    {
        await Seed();
        var source = new FixedGapSource(NextDay);
        var hold = new DailyBarHold(NextDay, "Held while settling");

        var answer = await Sut(null, hold, source).GetLatestClosingPrices(["XLON:ABCD"]);

        answer.Should().Contain("| XLON:ABCD | 2026-04-08 | 450.00 | +10.00 | +2.27% |");
        answer.Should().NotContain("Sessions with no verified close");
    }

    [Fact]
    public async Task ANewerCloseWithoutAComparablePreviousCloseStatesNoChange()
    {
        await Seed();

        var result = await Sut(new FixedSource(new NewerClose(NextDay, 460m, null)))
            .GetLatestClosingPrices(["XLON:ABCD"]);

        result.Should().Contain("| XLON:ABCD | 2026-04-09 | 460.00 | — | — |");
    }

    [Fact]
    public async Task AHeldOrAlreadyStoredSessionIsNeverStated()
    {
        await Seed();
        var hold = new DailyBarHold(NextDay, "_The 2026-04-09 session is released later._");
        var held = new FixedSource(new NewerClose(NextDay, 460m, 450m));

        var heldResult = await Sut(held, hold).GetLatestClosingPrices(["XLON:ABCD"]);
        var storedResult = await Sut(new FixedSource(new NewerClose(BarDay, 460m, 440m)))
            .GetLatestClosingPrices(["XLON:ABCD"]);

        held.Calls.Should().ContainSingle().Which.Hold.Should().Be(hold);
        heldResult.Should().NotContain(Heading).And.NotContain("460.00");
        storedResult.Should().NotContain(Heading).And.NotContain("460.00");
    }

    [Fact]
    public async Task AListingWithoutATradedBarStillStatesItsClose()
    {
        await Seed(volume: 0);
        var source = new FixedSource(new NewerClose(NextDay, 460m, 450m));

        var outcome = AnswerOutcome.Begin();
        var result = await Sut(source).GetLatestClosingPrices(["XLON:ABCD"]);

        result.Should().Contain("| XLON:ABCD | — | No data |");
        result.Should().Contain("| XLON:ABCD | 2026-04-09 | 460.00 | +10.00 | +2.22% |");
        result.Should().Contain("XLON:ABCD in GBP");
        outcome.Read().Outcome.Should().BeNull();
    }

    [Fact]
    public async Task AFailingSourceLeavesTheStoredAnswer()
    {
        await Seed();
        var before = await Sut(null).GetLatestClosingPrices(["XLON:ABCD"]);

        var after = await Sut(new FailingSource(new InvalidOperationException("source down")))
            .GetLatestClosingPrices(["XLON:ABCD"]);

        after.Should().Be(before);
    }
}
