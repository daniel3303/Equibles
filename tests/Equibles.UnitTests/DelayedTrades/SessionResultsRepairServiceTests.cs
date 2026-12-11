using System.Net;
using Equibles.CommonStocks.Data.Models;
using Equibles.DelayedTrades.BusinessLogic;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.SessionResults;
using Equibles.DelayedTrades.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Gpw.SessionResults;
using Equibles.Prices.Data.Prices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: each settled session date in the horizon is compared once with the exchange's recorded session table.
/// A missing session is written, a zero-volume or flattened feed bar is replaced (keeping its adjustment factor) and
/// becomes venue-owned, a healthy feed bar is kept and stays the feed's, a series on another split basis is skipped and
/// counted, a line that did not trade is never written; every date, one without a session included, is marked so a
/// rerun asks nothing.
/// </summary>
public class SessionResultsRepairServiceTests
{
    private const string Orlen = "PLPKN0000018";
    private const string Pzu = "PLPZU0000011";
    private const string CdProjekt = "PLOPTTC00011";
    private const string Talex = "PLTALEX00017";
    private const string Energa = "PLENERG00022";
    private static readonly DateOnly October2 = new(2026, 10, 2);
    private static readonly DateOnly October4 = new(2026, 10, 4);
    private static readonly DateOnly October5 = new(2026, 10, 5);
    private static readonly DateOnly October6 = new(2026, 10, 6);
    private static readonly EquityMarket Warsaw = EquityMarketCatalog.All.Single(market =>
        market.Code == "gpw"
    );

    private static byte[] Page(string name) =>
        File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "EquityMarkets", "Gpw", name)
        );

    private static (SessionResultsRepairService Service, DelayedTradeTestHandler Handler) Repairer(
        DelayedTradeDbFixture db,
        params string[] pages
    )
    {
        var handler = new DelayedTradeTestHandler(
            pages.Select(page => (HttpStatusCode.OK, Page(page), (Uri)null))
        );
        var options = Options.Create(
            new DelayedTradeScraperOptions
            {
                SessionResultsSettleDays = 3,
                SessionResultsHorizonDays = 3,
                SessionResultsRequestDelaySeconds = 0,
            }
        );
        var service = new SessionResultsRepairService(
            db.ScopeFactory,
            new DelayedTradeBarWriter(db.ScopeFactory, NullLogger<DelayedTradeBarWriter>.Instance),
            options,
            NullLogger<SessionResultsRepairService>.Instance
        );
        return (service, handler);
    }

    // A Warsaw morning of the given local date.
    private static DateTime MorningUtc(DateOnly localToday) =>
        localToday.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc);

    private static Task<SessionResultsRepairPass> Run(
        SessionResultsRepairService service,
        DelayedTradeTestHandler handler,
        DateOnly localToday
    ) =>
        service.Repair(
            Warsaw,
            new GpwSessionResultsSource(new HttpClient(handler)),
            MorningUtc(localToday),
            CancellationToken.None
        );

    private static EquityListing Listing(DelayedTradeDbFixture db, string ticker, string isin) =>
        db.ListingOf(db.SeedListing(ticker, isin, mic: "XWAR", country: "PL", currency: "PLN"));

    private static DelayedTradeImportPartition Marker(DelayedTradeDbFixture db, DateOnly date)
    {
        using var context = db.NewContext();
        return context
            .Set<DelayedTradeImportPartition>()
            .SingleOrDefault(row =>
                row.Dataset == DelayedTradeDataset.SessionResultsRepair
                && row.ScopeKey == "gpw"
                && row.PartitionDate == date
            );
    }

    [Fact]
    public async Task OrlensPlaceholders_AreReplacedOnTheFifthThenTheSixth()
    {
        var db = new DelayedTradeDbFixture();
        var listing = Listing(db, "PKN", Orlen);
        db.SeedPrice(
            listing,
            October2,
            close: 144.32m,
            sourceTicker: "PKN",
            volume: 1_689_904,
            open: 144.00m
        );
        db.SeedPrice(listing, October5, close: 144.32m, sourceTicker: "PKN", volume: 0);
        db.SeedPrice(listing, October6, close: 144.32m, sourceTicker: "PKN", volume: 0);
        var (service, handler) = Repairer(
            db,
            "archive.2026-10-05.excerpt.html",
            "archive.2026-10-06.excerpt.html"
        );

        // With a three-day delay and horizon, local 10-08 asks 10-05 and local 10-09 asks 10-06.
        var first = await Run(service, handler, new DateOnly(2026, 10, 8));
        var second = await Run(service, handler, new DateOnly(2026, 10, 9));

        first.Should().Be(new SessionResultsRepairPass(1, 1, null));
        second.Should().Be(new SessionResultsRepairPass(1, 1, null));
        var rows = db.Prices(listing.Id);
        rows[0].SourceTicker.Should().Be("PKN", "the traded feed bar before them is the feed's");
        var fifth = rows.Single(row => row.Date == October5);
        fifth.SourceTicker.Should().Be("XWAR:PLPKN0000018");
        (fifth.Open, fifth.High, fifth.Low, fifth.Close, fifth.AdjustedClose, fifth.Volume)
            .Should()
            .Be((145.80m, 149.96m, 145.28m, 149.58m, 149.58m, 1_189_780L));
        var sixth = rows.Single(row => row.Date == October6);
        sixth.SourceTicker.Should().Be("XWAR:PLPKN0000018");
        (sixth.Open, sixth.High, sixth.Low, sixth.Close, sixth.Volume)
            .Should()
            .Be((149.98m, 151.16m, 147.30m, 149.96m, 1_659_591L));
        Marker(db, October5).BarsOverwroteFeedBar.Should().Be(1);
        Marker(db, October6).BarsOverwroteFeedBar.Should().Be(1);
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task AHealthyFeedBar_IsKeptAndStaysTheFeeds()
    {
        var db = new DelayedTradeDbFixture();
        var pzu = Listing(db, "PZU", Pzu);
        db.SeedPrice(pzu, October2, close: 69.82m, sourceTicker: "PZU", volume: 1_249_229);
        db.SeedPrice(
            pzu,
            October5,
            close: 71.40m,
            sourceTicker: "PZU",
            volume: 968_000,
            open: 70.58m
        );
        var talex = Listing(db, "TLX", Talex);
        db.SeedPrice(talex, October2, close: 17.30m, sourceTicker: "TLX", volume: 300);
        db.SeedPrice(talex, October5, close: 17.30m, sourceTicker: "TLX", volume: 555);
        var (service, handler) = Repairer(db, "archive.2026-10-05.excerpt.html");

        await Run(service, handler, new DateOnly(2026, 10, 8));

        var kept = db.Prices(pzu.Id).Single(row => row.Date == October5);
        kept.SourceTicker.Should().Be("PZU");
        kept.Volume.Should().Be(968_000L, "small differences of a healthy feed bar are left alone");
        db.Prices(talex.Id)
            .Single(row => row.Date == October5)
            .SourceTicker.Should()
            .Be("TLX", "the exchange's session traded at that one price too");
        var marker = Marker(db, October5);
        marker.MatchedCount.Should().Be(2);
        marker.BarsOverwroteFeedBar.Should().Be(0);
        marker.BarsInserted.Should().Be(0);
    }

    [Fact]
    public async Task AFlattenedFeedBarWithVolume_IsReplacedKeepingItsAdjustmentFactor()
    {
        var db = new DelayedTradeDbFixture();
        var listing = Listing(db, "CDR", CdProjekt);
        db.SeedPrice(
            listing,
            October2,
            close: 253.50m,
            sourceTicker: "CDR",
            volume: 182_009,
            adjustedClose: 240.825m
        );
        db.SeedPrice(
            listing,
            October5,
            close: 255.60m,
            sourceTicker: "CDR",
            volume: 194_643,
            adjustedClose: 242.82m
        );
        var (service, handler) = Repairer(db, "archive.2026-10-05.excerpt.html");

        await Run(service, handler, new DateOnly(2026, 10, 8));

        var row = db.Prices(listing.Id).Single(price => price.Date == October5);
        row.SourceTicker.Should().Be("XWAR:PLOPTTC00011");
        (row.Open, row.High, row.Low, row.Close, row.Volume)
            .Should()
            .Be((255.00m, 257.40m, 251.60m, 255.60m, 194_643L));
        row.AdjustedClose.Should()
            .Be(242.82m, "the replaced row keeps the feed's adjustment factor");
    }

    [Fact]
    public async Task ASeriesOnAnotherSplitBasis_IsSkippedAndCounted()
    {
        var db = new DelayedTradeDbFixture();
        var listing = Listing(db, "PKN", Orlen);
        // The feed restated the series ten to one after a later split; the exchange's archive never does.
        db.SeedPrice(listing, October2, close: 14.432m, sourceTicker: "PKN", volume: 16_899_040);
        db.SeedPrice(listing, October5, close: 14.432m, sourceTicker: "PKN", volume: 0);
        var (service, handler) = Repairer(db, "archive.2026-10-05.excerpt.html");

        var pass = await Run(service, handler, new DateOnly(2026, 10, 8));

        pass.Marked.Should().Be(1);
        var row = db.Prices(listing.Id).Single(price => price.Date == October5);
        row.SourceTicker.Should().Be("PKN");
        row.Close.Should().Be(14.432m);
        row.Volume.Should().Be(0L);
        Marker(db, October5).BarsSkippedBasis.Should().Be(1);
    }

    [Fact]
    public async Task AListingWithNoRows_IsFilled_AndALineThatDidNotTradeIsNeverWritten()
    {
        var db = new DelayedTradeDbFixture();
        var pzu = Listing(db, "PZU", Pzu);
        var energa = Listing(db, "ENG", Energa);
        var (service, handler) = Repairer(db, "archive.2026-10-05.excerpt.html");

        await Run(service, handler, new DateOnly(2026, 10, 8));

        var row = db.Prices(pzu.Id).Single();
        row.SourceTicker.Should().Be("XWAR:PLPZU0000011");
        (row.Date, row.Open, row.High, row.Low, row.Close, row.AdjustedClose, row.Volume)
            .Should()
            .Be((October5, 70.58m, 71.40m, 69.50m, 71.40m, 71.40m, 968_608L));
        VenuePriceSource.IsVenueOwned(row).Should().BeTrue();
        db.Prices(energa.Id).Should().BeEmpty("a line that did not trade has no bar");
        Marker(db, October5).BarsInserted.Should().Be(1);
    }

    [Fact]
    public async Task ARerun_AsksAndWritesNothing()
    {
        var db = new DelayedTradeDbFixture();
        var listing = Listing(db, "PKN", Orlen);
        db.SeedPrice(listing, October2, close: 144.32m, sourceTicker: "PKN", volume: 1_689_904);
        db.SeedPrice(listing, October5, close: 144.32m, sourceTicker: "PKN", volume: 0);
        var (service, handler) = Repairer(db, "archive.2026-10-05.excerpt.html");
        await Run(service, handler, new DateOnly(2026, 10, 8));
        var before = db.Prices(listing.Id);

        // The handler holds no further page: any request would throw.
        var rerun = await Run(service, handler, new DateOnly(2026, 10, 8));

        rerun.Should().Be(SessionResultsRepairPass.Idle);
        handler.Requests.Should().HaveCount(1);
        db.Prices(listing.Id).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task ADateWithoutASession_IsMarkedAndNotAskedAgain()
    {
        var db = new DelayedTradeDbFixture();
        Listing(db, "PKN", Orlen);
        var (service, handler) = Repairer(db, "archive.2026-10-04.no-session.excerpt.html");

        var pass = await Run(service, handler, new DateOnly(2026, 10, 7));
        var rerun = await Run(service, handler, new DateOnly(2026, 10, 7));

        pass.Should().Be(new SessionResultsRepairPass(1, 1, null));
        rerun.Should().Be(SessionResultsRepairPass.Idle);
        var marker = Marker(db, October4);
        marker.Should().NotBeNull();
        marker.IsinCount.Should().Be(0);
        using var context = db.NewContext();
        context
            .Set<DelayedTradeFileCapture>()
            .Single()
            .Outcome.Should()
            .Be(DelayedTradeFetchOutcome.NoSession);
    }

    [Fact]
    public async Task AnUnreadablePage_LeavesTheDateDue()
    {
        var db = new DelayedTradeDbFixture();
        var listing = Listing(db, "PKN", Orlen);
        db.SeedPrice(listing, October5, close: 144.32m, sourceTicker: "PKN", volume: 0);
        var page = Page("archive.2026-10-05.excerpt.html");
        var handler = new DelayedTradeTestHandler([
            (HttpStatusCode.OK, page[..(page.Length / 2)], null),
        ]);
        var (service, _) = Repairer(db);

        var pass = await Run(service, handler, new DateOnly(2026, 10, 8));

        pass.Requested.Should().Be(1);
        pass.Marked.Should().Be(0);
        pass.Error.Should().Contain("unreadable");
        Marker(db, October5).Should().BeNull();
        db.Prices(listing.Id).Single().Volume.Should().Be(0L);
        using var context = db.NewContext();
        context
            .Set<DelayedTradeFileCapture>()
            .Single()
            .Outcome.Should()
            .Be(DelayedTradeFetchOutcome.Unreadable);
    }
}
