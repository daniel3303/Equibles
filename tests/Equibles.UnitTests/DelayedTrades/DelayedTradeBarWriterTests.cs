using Equibles.CommonStocks.Data.Models;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Sessions;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Data.Prices;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: a settled, valid session bar is inserted as a venue-owned row; a feed row that traded keeps
/// its bar, whose close is a published one and not the last trade; a feed row without a trade is filled
/// on the same basis and its ownership flips, keeping a rebased adjusted close; one on another split
/// basis is left to the reconcile; a venue row is re-derived in place and an equal
/// one is untouched; an invalid, unsettled or identity-stale bar never reaches the store.
/// </summary>
public class DelayedTradeBarWriterTests
{
    private const string Isin = "PTPTC0AM0009";
    private static readonly DateOnly Session = new(2026, 9, 15);
    private static readonly DateOnly LocalToday = new(2026, 9, 16);

    private static DelayedTradeSessionBar Bar(
        decimal open = 0.0891m,
        decimal high = 0.0899m,
        decimal low = 0.0890m,
        decimal close = 0.0890m,
        long volume = 677_437,
        DateOnly? date = null,
        string venue = "XLIS",
        string isin = Isin
    ) => new(isin, venue, date ?? Session, open, high, low, close, volume, volume, 51, 0, null);

    private static DelayedTradeBarWriter Writer(DelayedTradeDbFixture db) =>
        new(db.ScopeFactory, NullLogger<DelayedTradeBarWriter>.Instance);

    [Fact]
    public async Task ANewSession_IsInsertedAsAVenueOwnedRow()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);

        var outcome = await Writer(db)
            .Write(db.Reference(issuer), Bar(), "EUR", LocalToday, CancellationToken.None);

        outcome.Should().Be(DelayedTradeBarOutcome.Inserted);
        var row = db.Prices(db.ListingOf(issuer).Id).Single();
        row.SourceTicker.Should().Be("XLIS:PTPTC0AM0009");
        row.Open.Should().Be(0.0891m);
        row.Close.Should().Be(0.0890m);
        row.AdjustedClose.Should().Be(0.0890m);
        row.Volume.Should().Be(677_437L);
        VenuePriceSource.IsVenueOwned(row).Should().BeTrue();
    }

    [Fact]
    public async Task AFeedRowWithoutATrade_IsFilledAndFlipsOwnership_KeepingARebasedAdjustedClose()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);
        var listing = db.ListingOf(issuer);
        db.SeedPrice(
            listing,
            Session,
            close: 0.0892m,
            sourceTicker: "PHR",
            volume: 0,
            adjustedClose: 0.0800m
        );

        var outcome = await Writer(db)
            .Write(db.Reference(issuer), Bar(), "EUR", LocalToday, CancellationToken.None);

        outcome.Should().Be(DelayedTradeBarOutcome.OverwroteFeedBar);
        var row = db.Prices(listing.Id).Single();
        row.SourceTicker.Should().Be("XLIS:PTPTC0AM0009");
        row.Close.Should().Be(0.0890m);
        row.Volume.Should().Be(677_437L);
        row.AdjustedClose.Should()
            .Be(0.0800m, "an adjusted close the feed rebased is the feed's to keep");
    }

    [Fact]
    public async Task AnUnadjustedFeedRow_TakesTheVenueCloseAsItsAdjustedClose()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);
        var listing = db.ListingOf(issuer);
        db.SeedPrice(listing, Session, close: 0.0892m, sourceTicker: "PHR", volume: 0);

        await Writer(db)
            .Write(db.Reference(issuer), Bar(), "EUR", LocalToday, CancellationToken.None);

        db.Prices(listing.Id).Single().AdjustedClose.Should().Be(0.0890m);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(60_000)]
    public async Task AFeedRowOnAnotherSplitBasis_IsLeftToTheReconcile(long volume)
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);
        var listing = db.ListingOf(issuer);
        db.SeedPrice(listing, Session, close: 0.89m, sourceTicker: "PHR", volume: volume);

        var outcome = await Writer(db)
            .Write(db.Reference(issuer), Bar(), "EUR", LocalToday, CancellationToken.None);

        outcome.Should().Be(DelayedTradeBarOutcome.SkippedBasis);
        var row = db.Prices(listing.Id).Single();
        row.Close.Should().Be(0.89m);
        row.SourceTicker.Should().Be("PHR");
    }

    // Closing prices the feed published: above the day's trades, among them, and further from the last trade of 0.0890 than two
    // closes on one basis lie apart, though that trade is among the prices the feed saw.
    [Theory]
    [InlineData(0.0891, 0.0899, 0.0890, 0.0902)]
    [InlineData(0.0891, 0.0899, 0.0890, 0.0895)]
    [InlineData(0.0890, 0.0890, 0.0890, 0.0890)]
    [InlineData(0.0860, 0.0895, 0.0860, 0.0902)]
    [InlineData(0.0899, 0.0899, 0.0899, 0.0899)]
    public async Task AFeedRowThatTraded_KeepsItsBarAndItsClosingPrice(
        double open,
        double high,
        double low,
        double close
    )
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);
        var listing = db.ListingOf(issuer);
        SeedFeedBar(db, listing, open, high, low, close);

        var outcome = await Writer(db)
            .Write(db.Reference(issuer), Bar(), "EUR", LocalToday, CancellationToken.None);

        outcome.Should().Be(DelayedTradeBarOutcome.KeptFeedBar);
        var row = db.Prices(listing.Id).Single();
        (row.Open, row.High, row.Low, row.Close)
            .Should()
            .Be(((decimal)open, (decimal)high, (decimal)low, (decimal)close));
        (row.SourceTicker, row.Volume, row.AdjustedClose).Should().Be(("PHR", 600_000L, 0.0800m));
    }

    // The feed withheld only that open, so its published close still outranks the last trade.
    [Fact]
    public async Task AFeedRowWithAWithheldOpen_KeepsItsBarAndItsClosingPrice()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);
        var listing = db.ListingOf(issuer);
        SeedFeedBar(db, listing, null, 0.0899, 0.0890, 0.0895);

        var outcome = await Writer(db)
            .Write(db.Reference(issuer), Bar(), "EUR", LocalToday, CancellationToken.None);

        outcome.Should().Be(DelayedTradeBarOutcome.KeptFeedBar);
        var row = db.Prices(listing.Id).Single();
        (row.Open, row.Close, row.SourceTicker).Should().Be((null, 0.0895m, "PHR"));
    }

    // Volume alone does not make a bar: a close 4% above every trade, and an open below the low.
    [Theory]
    [InlineData(0.0860, 0.0860, 0.0855, 0.0896)]
    [InlineData(0.0880, 0.0899, 0.0890, 0.0890)]
    public async Task AFeedRowNoSessionCanHave_IsStillReplaced(
        double open,
        double high,
        double low,
        double close
    )
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);
        var listing = db.ListingOf(issuer);
        SeedFeedBar(db, listing, open, high, low, close);

        var outcome = await Writer(db)
            .Write(db.Reference(issuer), Bar(), "EUR", LocalToday, CancellationToken.None);

        outcome.Should().Be(DelayedTradeBarOutcome.OverwroteFeedBar);
        db.Prices(listing.Id).Single().SourceTicker.Should().Be("XLIS:PTPTC0AM0009");
    }

    private static void SeedFeedBar(
        DelayedTradeDbFixture db,
        EquityListing listing,
        double? open,
        double high,
        double low,
        double close
    )
    {
        using var context = db.NewContext();
        context.Add(
            new EquityDailyStockPrice
            {
                EquityListingId = listing.Id,
                SourceTicker = "PHR",
                Date = Session,
                Open = (decimal?)open,
                High = (decimal)high,
                Low = (decimal)low,
                Close = (decimal)close,
                AdjustedClose = 0.0800m,
                Volume = 600_000,
            }
        );
        context.SaveChanges();
    }

    [Fact]
    public async Task AVenueRow_IsRederivedInPlace_AndAnEqualBarIsUnchanged()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);
        var listing = db.ListingOf(issuer);
        var writer = Writer(db);
        await writer.Write(db.Reference(issuer), Bar(), "EUR", LocalToday, CancellationToken.None);

        (await writer.Write(db.Reference(issuer), Bar(), "EUR", LocalToday, CancellationToken.None))
            .Should()
            .Be(DelayedTradeBarOutcome.Unchanged);
        (
            await writer.Write(
                db.Reference(issuer),
                Bar(volume: 677_000),
                "EUR",
                LocalToday,
                CancellationToken.None
            )
        )
            .Should()
            .Be(DelayedTradeBarOutcome.Rederived, "a next-day cancellation lowers the volume");

        db.Prices(listing.Id).Single().Volume.Should().Be(677_000L);
    }

    [Fact]
    public async Task AnInvalidOrUnsettledBar_NeverReachesTheStore()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);
        var writer = Writer(db);

        (
            await writer.Write(
                db.Reference(issuer),
                Bar(high: 0.0880m),
                "EUR",
                LocalToday,
                CancellationToken.None
            )
        )
            .Should()
            .Be(DelayedTradeBarOutcome.SkippedInvalid);
        (await writer.Write(db.Reference(issuer), Bar(), "EUR", Session, CancellationToken.None))
            .Should()
            .Be(DelayedTradeBarOutcome.Unsettled, "the session's own local date is not settled");

        db.Prices(db.ListingOf(issuer).Id).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABarMissingATradedExtreme_IsRejectedBesideATradedFeedRow(bool missingHigh)
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);
        var listing = db.ListingOf(issuer);
        db.SeedPrice(listing, Session, close: 0.0892m, sourceTicker: "PHR", volume: 600_000);
        var bar = missingHigh ? Bar() with { High = null } : Bar() with { Low = null };

        var outcome = await Writer(db)
            .Write(db.Reference(issuer), bar, "EUR", LocalToday, CancellationToken.None);

        outcome.Should().Be(DelayedTradeBarOutcome.SkippedInvalid);
        var row = db.Prices(listing.Id).Single();
        (row.SourceTicker, row.Close, row.Volume).Should().Be(("PHR", 0.0892m, 600_000L));
    }

    [Fact]
    public async Task AStaleIdentity_IsSkipped()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing("PHR", Isin);
        var reference = db.Reference(issuer);
        using (var context = db.NewContext())
        {
            var listing = context
                .Set<EquityListing>()
                .Single(row => row.Id == reference.EquityListingId);
            listing.Active = false;
            context.SaveChanges();
        }

        (await Writer(db).Write(reference, Bar(), "EUR", LocalToday, CancellationToken.None))
            .Should()
            .Be(DelayedTradeBarOutcome.SkippedIdentity);
        (await Writer(db).Write(reference, Bar(), "GBX", LocalToday, CancellationToken.None))
            .Should()
            .Be(DelayedTradeBarOutcome.SkippedIdentity, "a pence file never writes a euro listing");
    }

    [Fact]
    public async Task APenceFile_WritesAPenceListingUnconverted()
    {
        var db = new DelayedTradeDbFixture();
        var issuer = db.SeedListing(
            "LLOY",
            "GB0008706128",
            mic: "XLON",
            country: "GB",
            currency: "GBP",
            multiplier: 0.01m
        );

        var outcome = await Writer(db)
            .Write(
                db.Reference(issuer),
                Bar(
                    open: 60m,
                    high: 61m,
                    low: 59m,
                    close: 60.5m,
                    isin: "GB0008706128",
                    venue: "XLON"
                ),
                "GBX",
                LocalToday,
                CancellationToken.None
            );

        outcome.Should().Be(DelayedTradeBarOutcome.Inserted);
        db.Prices(db.ListingOf(issuer).Id)
            .Single()
            .Close.Should()
            .Be(60.5m, "the store keeps the quotation unit; display multiplies");
    }
}
