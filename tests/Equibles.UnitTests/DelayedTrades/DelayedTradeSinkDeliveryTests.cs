using Equibles.CommonStocks.Data.Models;
using Equibles.DelayedTrades.BusinessLogic;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.DelayedTrades;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: a settled session reaches every sink even when its delivery fails or the process stops after the daily
/// marker is written. The exact file the marker names is kept until each sink took it and is offered again from disk,
/// after a restart and hourly, with no venue request and no change to the daily bars; a file a later derivation
/// replaced is never offered, a correction is offered as one, and a file that cannot be delivered is reported.
/// </summary>
public class DelayedTradeSinkDeliveryTests : IDisposable
{
    private static readonly EquityMarket Lisbon = EquityMarketCatalog.TryGet("euronext-lisbon");
    private static readonly EquityMarket Amsterdam = EquityMarketCatalog.TryGet(
        "euronext-amsterdam"
    );
    private static readonly DateOnly Session = RecordedLisbon.Session;

    // 06:00 Lisbon on the day after the session: the venue's previous-session file has flipped to it.
    private static readonly DateTime NextDay = RecordedLisbon.At(5, 0).AddDays(1);

    // Everything the recorded rows print of PTPTC0AM0009.
    private const decimal Quantity = 677_308m;

    // A trade of the session the venue cancels the next day, as the recorded rows print it.
    private const string Cancellation =
        "\"2026-09-15T14:51:53.207278Z\",\"2026-09-15T14:51:53.207319Z\",\"PTPTC0AM0009\",\"0.0891000\",\"50000.0\",\"MONE\",\"EUR\",\"1\",\"-\",\"CANC\",\"-\",\"-\",\"-\",\"-\",\"XLIS\",\"\",\"1OIACB2AV\",\"\",\"-\",\"XLIS\"";

    private readonly string _cacheRoot = Path.Combine(
        Path.GetTempPath(),
        $"sink-delivery-test-{Guid.NewGuid():N}"
    );
    private readonly ScriptedVenue _venue = new();
    private readonly MinuteStoreSink _sink = new();

    public void Dispose()
    {
        if (Directory.Exists(_cacheRoot))
            Directory.Delete(_cacheRoot, recursive: true);
    }

    private DelayedTradeScraperOptions ScraperOptions => new() { PartCacheDirectory = _cacheRoot };

    private DelayedTradeDbFixture LisbonDatabase(params IDelayedTradeSessionSink[] sinks)
    {
        var db = DelayedTradeLane.Database(
            _venue,
            ScraperOptions,
            Lisbon,
            sinks.Length == 0 ? [_sink] : sinks
        );
        db.SeedListing("PHR", "PTPTC0AM0009");
        return db;
    }

    private DelayedTradeLane Start(DelayedTradeDbFixture db, EquityMarket market = null) =>
        new(db, ScraperOptions, market ?? Lisbon);

    private static DelayedTradeFile Previous(DateTime at, params string[] extraRows) =>
        RecordedLisbon.File(DelayedTradeWindow.PreviousSession, at, extraRows: extraRows);

    private void VenueGoesDown()
    {
        _venue.Current = () => throw new HttpRequestException("down");
        _venue.Previous = () => throw new HttpRequestException("down");
        _venue.Fetches.Clear();
    }

    private static DelayedTradeImportPartition Marker(DelayedTradeDbFixture db)
    {
        using var context = db.NewContext();
        return context
            .Set<DelayedTradeImportPartition>()
            .Single(row => row.Dataset == DelayedTradeDataset.SettledBars);
    }

    private static List<Error> Errors(DelayedTradeDbFixture db)
    {
        using var context = db.NewContext();
        return context.Set<Error>().ToList();
    }

    private int KeptDeliveries() =>
        Directory.Exists(Path.Combine(_cacheRoot, "sink-deliveries"))
            ? Directory
                .GetFiles(
                    Path.Combine(_cacheRoot, "sink-deliveries"),
                    "session.json",
                    SearchOption.AllDirectories
                )
                .Length
            : 0;

    private void DamageKeptFiles()
    {
        foreach (
            var content in Directory
                .GetFiles(_cacheRoot, "*", SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(path).Length == 64)
        )
            File.WriteAllBytes(content, [1, 2, 3]);
    }

    // Runs another worker's tick once a lost delivery is being reported: after it was judged lost, before its file goes.
    private static void WhenReportedLost(DelayedTradeDbFixture db, Func<Task> otherWorker) =>
        db.BeforeSave = context =>
        {
            if (
                !context
                    .ChangeTracker.Entries<Error>()
                    .Any(entry => entry.Entity.Context == $"DelayedTradesDelivery({Lisbon.Code})")
            )
                return;
            db.BeforeSave = null;
            otherWorker().GetAwaiter().GetResult();
        };

    // Settles the session into the daily bars while the sink is as the test left it: from the venue's own file, or
    // from the kept closing file once the venue's file stays behind.
    private async Task<DateTime> SettleDaily(
        DelayedTradeLane lane,
        bool fallback,
        CancellationToken stoppingToken = default
    )
    {
        if (!fallback)
        {
            _venue.Previous = () => Previous(NextDay);
            await lane.Tick(NextDay, stoppingToken);
            return NextDay;
        }
        _venue.Previous = () => RecordedLisbon.Missing(DelayedTradeWindow.PreviousSession, NextDay);
        _venue.Current = () =>
            RecordedLisbon.File(DelayedTradeWindow.CurrentSession, RecordedLisbon.AfterTheWindow);
        await lane.Tick(RecordedLisbon.AfterTheWindow, stoppingToken);
        var open = NextDay.AddHours(2);
        _venue.Current = () => RecordedLisbon.Missing(DelayedTradeWindow.CurrentSession, open);
        await lane.Tick(open, stoppingToken);
        return open;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailedDelivery_IsMadeFromTheKeptFile_WithoutTheVenueOrADailyWrite(
        bool fallback,
        bool restart
    )
    {
        var db = LisbonDatabase();
        var lane = Start(db);
        _sink.Fail();
        var settledAt = await SettleDaily(lane, fallback);
        var marker = Marker(db);
        _sink.Stored.Should().BeEmpty();
        Errors(db).Should().Contain(error => error.Context.EndsWith("sink MinuteStoreSink"));

        VenueGoesDown();
        _sink.Recover();
        if (restart)
            lane = Start(db);
        lane.State.LastRecheckDate = Session.AddDays(1);
        lane.State.SettledThroughDate = Session;
        await lane.Tick(settledAt.AddHours(1));

        _venue.Fetches.Should().NotContain(DelayedTradeWindow.PreviousSession);
        _sink.Stored[Session]["PHR"].Should().Be(Quantity);
        Marker(db).Should().BeEquivalentTo(marker, "the daily session is not written again");
        KeptDeliveries().Should().Be(0);

        var offers = _sink.Offers.Count;
        await lane.Tick(settledAt.AddHours(2));
        await Start(db).Tick(settledAt.AddHours(2));
        _sink.Offers.Should().HaveCount(offers, "a delivered session is not delivered again");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliveryCutShortByAStop_IsMadeAfterTheRestart(bool fallback)
    {
        var db = LisbonDatabase();
        using var stopping = new CancellationTokenSource();
        _sink.BeforeStore = _ =>
        {
            stopping.Cancel();
            throw new OperationCanceledException(stopping.Token);
        };
        var settle = () => SettleDaily(Start(db), fallback, stopping.Token);
        await settle.Should().ThrowAsync<OperationCanceledException>();
        Marker(db).PartitionDate.Should().Be(Session, "the daily marker was already written");

        VenueGoesDown();
        _sink.Recover();
        await Start(db).Tick(NextDay.AddHours(3));

        _sink.Stored.Should().ContainKey(Session);
        KeptDeliveries().Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedCorrection_ReachesASinkThatHoldsTheEarlierFile(bool settlePassFirst)
    {
        var db = LisbonDatabase();
        var lane = Start(db);
        await SettleDaily(lane, fallback: false);
        var before = _sink.Stored[Session]["PHR"];

        // The day's recheck derives the corrected file, and the sink fails on it.
        _sink.Fail();
        var recheck = NextDay.AddHours(5);
        _venue.Previous = () => Previous(recheck, Cancellation);
        await lane.Tick(recheck);
        Marker(db).RederivedCount.Should().Be(1);

        _sink.Recover();
        if (!settlePassFirst)
            VenueGoesDown();
        lane = Start(db);
        await lane.Tick(NextDay.AddHours(settlePassFirst ? 24 : 6));

        _sink.Stored[Session]["PHR"].Should().Be(before - 50_000m);
        KeptDeliveries().Should().Be(0);
    }

    [Fact]
    public async Task FileALaterDerivationReplaced_IsNeverDelivered()
    {
        var db = LisbonDatabase();
        var lane = Start(db);
        _sink.Fail();
        await SettleDaily(lane, fallback: false);
        _sink.Recover();
        var recheck = NextDay.AddHours(5);
        _venue.Previous = () => Previous(recheck, Cancellation);
        lane.State.LastSettleAttemptUtc = recheck.AddHours(-2);

        await lane.Tick(recheck);
        VenueGoesDown();
        await Start(db).Tick(recheck.AddHours(1));

        _sink.Stored[Session]["PHR"].Should().Be(Quantity - 50_000m);
        KeptDeliveries().Should().Be(0);
    }

    [Fact]
    public async Task VenueServingALaterFile_TheMarkedFileIsTheOneDelivered()
    {
        var db = LisbonDatabase();
        _sink.Fail();
        await SettleDaily(Start(db), fallback: false);

        // A settle pass that is no recheck leaves the marked session as it is, whatever the venue serves by now.
        _sink.Recover();
        var later = NextDay.AddHours(1);
        _venue.Previous = () => Previous(later, Cancellation);
        await Start(db).Tick(later);

        Marker(db).RederivedCount.Should().Be(0);
        _sink.Stored[Session]["PHR"].Should().Be(Quantity);
        KeptDeliveries().Should().Be(0);
    }

    [Fact]
    public async Task CorrectionWhoseMarkerWasNeverWritten_LeavesTheMarkedFileToDeliver()
    {
        var db = LisbonDatabase();
        var lane = Start(db);
        _sink.Fail();
        await SettleDaily(lane, fallback: false);
        db.BeforeSave = context =>
        {
            if (
                context
                    .ChangeTracker.Entries<DelayedTradeImportPartition>()
                    .Any(entry =>
                        entry.Entity.Dataset == DelayedTradeDataset.SettledBars
                        && entry.State == EntityState.Modified
                    )
            )
                throw new DbUpdateException("simulated lost connection");
        };
        var recheck = NextDay.AddHours(5);
        _venue.Previous = () => Previous(recheck, Cancellation);
        await lane.Tick(recheck);
        db.BeforeSave = null;
        Marker(db).RederivedCount.Should().Be(0);

        VenueGoesDown();
        _sink.Recover();
        await Start(db).Tick(recheck.AddHours(1));

        _sink.Stored[Session]["PHR"].Should().Be(Quantity, "the daily marker names the first file");
        KeptDeliveries().Should().Be(0);
    }

    [Fact]
    public async Task PartialSession_IsDeliveredAsPartial_AndThenWhole()
    {
        var db = DelayedTradeLane.Database(_venue, ScraperOptions, Amsterdam, _sink);
        db.SeedListing("HYDRA", "NL0009391242", mic: "XAMS", country: "NL");
        db.SeedListing("VBTC", "DE000A28M8D0", mic: "XAMC", country: "NL", currency: "USD");
        var session = new DateOnly(2026, 12, 8);
        var at = TradesFixture.AmsterdamFetchedAt;
        var lane = Start(db, Amsterdam);
        _sink.Fail();
        _venue.Previous = () =>
            TradesFixture.WithFunds(
                TradesFixture.Served(
                    TradesFixture.Zip(TradesFixture.Csv(TradesFixture.AmsterdamEquitiesExcerpt)),
                    DelayedTradeWindow.PreviousSession,
                    at,
                    "AMS"
                ),
                TradesFixture.FundsFailing(new HttpRequestException("403 Forbidden"))
            );
        await lane.Tick(at);

        VenueGoesDown();
        _sink.Recover();
        await lane.Tick(at.AddHours(1));
        _sink.Offers[^1].Should().Be((session, DelayedTradeSettleOutcome.AlreadyImported, false));
        _sink.Stored[session].Keys.Should().Equal("HYDRA");

        _sink.Fail();
        _venue.Previous = () => TradesFixture.Amsterdam(fetchedAt: at.AddHours(2));
        await lane.Tick(at.AddHours(2));
        VenueGoesDown();
        _sink.Recover();
        await Start(db, Amsterdam).Tick(at.AddHours(3));
        _sink.Offers[^1].Should().Be((session, DelayedTradeSettleOutcome.Rederived, true));
        _sink.Stored[session].Keys.Should().BeEquivalentTo("HYDRA", "VBTC");
        KeptDeliveries().Should().Be(0);
    }

    private sealed class SecondSink : MinuteStoreSink;

    [Fact]
    public async Task OneOfTwoSinksFailing_IsTheOnlyOneOfferedTheSessionAgain()
    {
        var steady = new SecondSink();
        var db = LisbonDatabase(_sink, steady);
        var lane = Start(db);
        _sink.Fail();
        await SettleDaily(lane, fallback: false);
        VenueGoesDown();

        await lane.Tick(NextDay.AddHours(1));
        KeptDeliveries().Should().Be(1, "one sink still lacks the session");
        _sink.Recover();
        await Start(db).Tick(NextDay.AddHours(2));

        steady.Offers.Should().ContainSingle();
        _sink.Stored.Should().ContainKey(Session);
        KeptDeliveries().Should().Be(0);
    }

    [Fact]
    public async Task SessionNoSinkTookWithinRetention_IsReportedOnce_AndItsFileDropped()
    {
        var db = LisbonDatabase();
        var lane = Start(db);
        _sink.Fail();
        await SettleDaily(lane, fallback: false);
        VenueGoesDown();
        var lastDay = Session
            .AddDays(new DelayedTradeScraperOptions().ClosingSessionRetentionDays)
            .ToDateTime(new TimeOnly(5, 0), DateTimeKind.Utc);
        await lane.Tick(lastDay);
        Errors(db).Should().NotContain(error => error.Message.Contains("was never delivered"));

        await lane.Tick(lastDay.AddDays(1));
        await Start(db).Tick(lastDay.AddDays(1).AddHours(1));

        Errors(db)
            .Should()
            .ContainSingle(error => error.Message.Contains("was never delivered"))
            .Which.Message.Should()
            .Contain("2026-09-15");
        Directory
            .GetFiles(_cacheRoot, "*", SearchOption.AllDirectories)
            .Should()
            .NotContain(path => path.Contains("sink-deliveries"));
    }

    [Fact]
    public async Task KeptFileDamagedOnDisk_IsReportedOnce_AndNeverOffered()
    {
        var db = LisbonDatabase();
        var lane = Start(db);
        _sink.Fail();
        await SettleDaily(lane, fallback: false);
        VenueGoesDown();
        _sink.Recover();
        var offers = _sink.Offers.Count;
        DamageKeptFiles();

        await lane.Tick(NextDay.AddHours(1));
        await lane.Tick(NextDay.AddHours(2));

        _sink.Offers.Should().HaveCount(offers);
        Errors(db)
            .Should()
            .ContainSingle(error => error.Message.Contains("could not be read back"));
        KeptDeliveries().Should().Be(0);
    }

    [Fact]
    public async Task WithoutASink_NothingIsKept()
    {
        var db = DelayedTradeLane.Database(_venue, ScraperOptions, Lisbon);
        db.SeedListing("PHR", "PTPTC0AM0009");

        await SettleDaily(Start(db), fallback: false);

        Marker(db).PartitionDate.Should().Be(Session);
        Directory.Exists(Path.Combine(_cacheRoot, "sink-deliveries")).Should().BeFalse();
    }

    [Fact]
    public async Task DiskThatRefusesTheFile_IsReported_AndTheSinkStillTakesTheSession()
    {
        var db = LisbonDatabase();
        Directory.CreateDirectory(_cacheRoot);
        await File.WriteAllTextAsync(
            Path.Combine(_cacheRoot, "sink-deliveries"),
            "not a directory"
        );

        await SettleDaily(Start(db), fallback: false);

        Marker(db).PartitionDate.Should().Be(Session);
        _sink.Stored.Should().ContainKey(Session);
        Errors(db).Should().Contain(error => error.Context.Contains("DelayedTradeDeliveryStore"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DamagedFile_ReplacedWhileItsLossIsReported_IsDeliveredAfterAll(bool corrected)
    {
        var db = LisbonDatabase();
        var lane = Start(db);
        _sink.Fail();
        await SettleDaily(lane, fallback: false);
        VenueGoesDown();
        DamageKeptFiles();
        var recheck = NextDay.AddHours(5);
        WhenReportedLost(
            db,
            async () =>
            {
                // The day's recheck: a corrected file, or the same bytes, which repair the damaged copy.
                _venue.Previous = () =>
                    corrected ? Previous(recheck, Cancellation) : Previous(recheck);
                await Start(db).Tick(recheck);
                VenueGoesDown();
            }
        );

        await lane.Tick(NextDay.AddHours(1));
        db.BeforeSave.Should().BeNull("the other worker ran");
        _sink.Recover();
        await Start(db).Tick(recheck.AddHours(1));

        _sink.Stored.Should().ContainKey(Session);
        _sink.Stored[Session]["PHR"].Should().Be(corrected ? Quantity - 50_000m : Quantity);
        KeptDeliveries().Should().Be(0);
    }

    [Fact]
    public async Task ExpiredFile_CorrectedWhileItsLossIsReported_IsDeliveredAfterAll()
    {
        var db = LisbonDatabase();
        var lane = Start(db);
        _sink.Fail();
        await SettleDaily(lane, fallback: false);
        VenueGoesDown();
        // A Monday past the retention, before and at its recheck: the venue's file never moved on and now corrects itself.
        var monday = new DateTime(2026, 9, 28, 5, 0, 0, DateTimeKind.Utc);
        var recheck = monday.AddHours(5);
        WhenReportedLost(
            db,
            async () =>
            {
                _venue.Previous = () => Previous(recheck, Cancellation);
                await Start(db).Tick(recheck);
                VenueGoesDown();
            }
        );

        await lane.Tick(monday);
        db.BeforeSave.Should().BeNull("the other worker ran");
        _sink.Recover();
        await Start(db).Tick(recheck.AddHours(1));

        _sink.Stored.Should().ContainKey(Session);
        _sink.Stored[Session]["PHR"].Should().Be(Quantity - 50_000m);
        KeptDeliveries().Should().Be(0);
    }

    [Fact]
    public async Task SessionThatExpiredWhileNoWorkerRan_IsOfferedOnceMoreBeforeItIsGivenUp()
    {
        var db = LisbonDatabase();
        _sink.Fail();
        await SettleDaily(Start(db), fallback: false);
        VenueGoesDown();
        _sink.Recover();

        await Start(db).Tick(NextDay.AddDays(20));

        _sink.Stored.Should().ContainKey(Session);
        Errors(db).Should().NotContain(error => error.Message.Contains("was never delivered"));
        KeptDeliveries().Should().Be(0);
    }

    [Fact]
    public async Task DamagedFile_TheVenueStillServes_IsKeptAgainFromItsBytes()
    {
        var db = LisbonDatabase();
        _sink.Fail();
        await SettleDaily(Start(db), fallback: false);
        DamageKeptFiles();
        await Start(db).Tick(NextDay.AddHours(1));

        VenueGoesDown();
        _sink.Recover();
        await Start(db).Tick(NextDay.AddHours(2));

        _sink.Stored.Should().ContainKey(Session);
        Errors(db).Should().NotContain(error => error.Message.Contains("could not be read back"));
    }

    // The marker is whole, every sink took its file and nothing is kept; one sink then lost its store.
    [Theory]
    [InlineData("equities without the funds file")]
    [InlineData("a later equities file")]
    [InlineData("the same hash, the funds file unread")]
    public async Task FileThatIsNotTheMarkedOne_IsNeverOfferedAsIt(string served)
    {
        var db = DelayedTradeLane.Database(_venue, ScraperOptions, Amsterdam, _sink);
        db.SeedListing("HYDRA", "NL0009391242", mic: "XAMS", country: "NL");
        db.SeedListing("VBTC", "DE000A28M8D0", mic: "XAMC", country: "NL", currency: "USD");
        var session = new DateOnly(2026, 12, 8);
        var at = TradesFixture.AmsterdamFetchedAt;
        // A funds file the venue answers missing has no hash, and neither has one that could not be fetched.
        var fundsServed = served != "the same hash, the funds file unread";
        DelayedTradeFile Marked() =>
            TradesFixture.Amsterdam(DelayedTradeWindow.PreviousSession, at, fundsServed);
        _venue.Previous = Marked;
        await Start(db, Amsterdam).Tick(at);
        _sink.Offers.Should().Equal((session, DelayedTradeSettleOutcome.Imported, true));
        KeptDeliveries().Should().Be(0);
        _sink.Offers.Clear();
        _sink.Stored.Clear();

        var other =
            served == "a later equities file"
                ? LaterEquities(Marked())
                : Marked() with
                {
                    Companions =
                    [
                        TradesFixture.FundsFailing(
                            new HttpRequestException("403 Forbidden")
                        )(Marked()),
                    ],
                };
        (other.SessionSha256 == Marked().SessionSha256).Should().Be(!fundsServed);
        _venue.Previous = () => other;
        await Start(db, Amsterdam).Tick(at.AddHours(1));

        _sink.Offers.Should().BeEmpty("the served file is not the one the marker names");
        KeptDeliveries().Should().Be(0);

        // The marked file itself is offered as before.
        _venue.Previous = Marked;
        await Start(db, Amsterdam).Tick(at.AddHours(2));
        _sink.Offers.Should().Equal((session, DelayedTradeSettleOutcome.AlreadyImported, true));
    }

    private static DelayedTradeFile LaterEquities(DelayedTradeFile marked)
    {
        var csv = TradesFixture.Csv(TradesFixture.AmsterdamEquitiesExcerpt).TrimEnd('\n');
        var last = csv[(csv.LastIndexOf('\n') + 1)..];
        return TradesFixture.Served(
            TradesFixture.Zip($"{csv}\n{last}\n"),
            marked.Window,
            marked.FetchedAtUtc,
            marked.LocationCode
        ) with
        {
            Companions = marked.Companions,
        };
    }
}
