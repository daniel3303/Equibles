using Equibles.CommonStocks.Data.Models;
using Equibles.DelayedTrades.BusinessLogic;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.BusinessLogic.Sessions;
using Equibles.DelayedTrades.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Euronext.DelayedTrades;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: a settle pass reads the session date from the file, writes one bar per matched verified
/// listing, records the capture and marks the partition once; a second pass is a no-op unless it
/// re-derives; a file matching nothing refuses the marker; an intraday poll upserts the latest
/// delayed print per listing, drops prints younger than the delay and never regresses a session.
/// </summary>
public class DelayedTradeImportServiceTests : IDisposable
{
    private static readonly EquityMarket Lisbon = EquityMarketCatalog.TryGet("euronext-lisbon");
    private static readonly EquityMarket Amsterdam = EquityMarketCatalog.TryGet(
        "euronext-amsterdam"
    );
    private static readonly DateTime SettleNow = new(2026, 9, 16, 3, 54, 32, DateTimeKind.Utc);

    // Each test's own: what a settle keeps for its sinks is found again by the next settle of the same session.
    private readonly string _cacheRoot = Path.Combine(
        Path.GetTempPath(),
        $"import-service-test-{Guid.NewGuid():N}"
    );

    public void Dispose()
    {
        if (Directory.Exists(_cacheRoot))
            Directory.Delete(_cacheRoot, recursive: true);
    }

    private sealed class FixtureSource(DelayedTradeFile file) : IDelayedTradeSource
    {
        private readonly EuronextDelayedTradeSource _inner = new(new HttpClient());
        public List<(string Location, DelayedTradeWindow Window)> Fetches { get; } = [];
        public int Parses { get; private set; }

        // Runs before the file's second reading, the one the bars come from: the listings are loaded by then.
        public Action BeforeTheBars { get; set; }
        public string SourceKey => EuronextDelayedTradeTerms.SourceKey;
        public DelayedTradeAttribution Attribution => EuronextDelayedTradeTerms.Attribution;

        public Task<DelayedTradeFile> Fetch(
            string locationCode,
            DelayedTradeWindow window,
            CancellationToken cancellationToken
        )
        {
            Fetches.Add((locationCode, window));
            return Task.FromResult(file with { Window = window });
        }

        public IEnumerable<DelayedTradePrint> Parse(
            DelayedTradeFile served,
            DelayedTradeParseCounters counters
        )
        {
            Parses++;
            if (Parses == 2)
                BeforeTheBars?.Invoke();
            return _inner.Parse(served, counters);
        }
    }

    private DelayedTradeImportService Service(
        DelayedTradeDbFixture db,
        DelayedTradeScraperOptions options = null
    ) =>
        new(
            db.ScopeFactory,
            new DelayedTradeBarWriter(db.ScopeFactory, NullLogger<DelayedTradeBarWriter>.Instance),
            Microsoft.Extensions.Options.Options.Create(
                options ?? new DelayedTradeScraperOptions { PartCacheDirectory = _cacheRoot }
            ),
            NullLogger<DelayedTradeImportService>.Instance
        );

    private static DelayedTradeFile NoSession() =>
        new(
            "euronext",
            "LIS",
            DelayedTradeWindow.CurrentSession,
            DelayedTradeFetchOutcome.NoSession,
            EuronextDelayedTradeSource.FileUrl("LIS", DelayedTradeWindow.CurrentSession).ToString(),
            EuronextDelayedTradeTerms.TermsUrl,
            null,
            0,
            SettleNow,
            null
        );

    [Fact]
    public async Task Settle_WritesTheMatchedBars_MarksTheSession_AndIsIdempotent()
    {
        var db = new DelayedTradeDbFixture();
        var pharol = db.SeedListing("PHR", "PTPTC0AM0009");
        var edp = db.SeedListing("EDP", "PTEDP0AM0009");
        db.SeedListing("RIZ", "PTRIZ0AM0009", mic: "ENXL");
        var source = new FixtureSource(TradesFixture.Lisbon());
        var service = Service(db);

        var first = await service.SettleSession(
            Lisbon,
            source,
            rederive: false,
            SettleNow,
            CancellationToken.None
        );

        first.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        first.SessionDate.Should().Be(new DateOnly(2026, 9, 15));
        source
            .Fetches.Should()
            .ContainSingle()
            .Which.Should()
            .Be(("LIS", DelayedTradeWindow.PreviousSession));
        var bar = db.Prices(db.ListingOf(pharol).Id).Single();
        bar.Date.Should().Be(new DateOnly(2026, 9, 15));
        bar.Close.Should().Be(0.0890m);
        bar.Volume.Should().Be(677_437L);
        bar.SourceTicker.Should().Be("XLIS:PTPTC0AM0009");
        var edpBar = db.Prices(db.ListingOf(edp).Id).Single();
        edpBar.Close.Should().Be(4.61m);
        edpBar.Volume.Should().Be(1_493L, "the three RFPT dark prints add volume");

        var partition = first.Partition;
        partition.Dataset.Should().Be(DelayedTradeDataset.SettledBars);
        partition.ScopeKey.Should().Be("euronext-lisbon");
        partition.MatchedCount.Should().Be(3);
        partition.BarsInserted.Should().Be(3);
        partition.UnmatchedCount.Should().Be(0);
        partition.CurrencyMismatchCount.Should().Be(1, "the synthetic USD print");
        partition.CancelledCount.Should().Be(1);
        partition.AmendedCount.Should().Be(1);
        partition.OutOfSessionCount.Should().Be(1, "the off-book print after midnight local");
        partition.DarkPrintCount.Should().Be(3);
        partition.FileSha256.Should().NotBeNullOrEmpty();
        partition.TermsUrl.Should().Be(EuronextDelayedTradeTerms.TermsUrl);

        using (var context = db.NewContext())
        {
            context.Set<DelayedTradeImportPartition>().Should().ContainSingle();
            var capture = context.Set<DelayedTradeFileCapture>().Single();
            capture.SessionDate.Should().Be(new DateOnly(2026, 9, 15));
            capture.Rows.Should().Be(69);
            capture.Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
        }

        var parsesAfterFirst = source.Parses;
        var second = await service.SettleSession(
            Lisbon,
            source,
            rederive: false,
            SettleNow.AddHours(1),
            CancellationToken.None
        );
        second.Outcome.Should().Be(DelayedTradeSettleOutcome.AlreadyImported);
        second.SessionDate.Should().Be(new DateOnly(2026, 9, 15));
        second.Partition.FileSha256.Should().Be(partition.FileSha256);
        source
            .Parses.Should()
            .Be(parsesAfterFirst, "the same file is recognised by its hash before any parse");
        db.Prices(db.ListingOf(pharol).Id).Should().ContainSingle();
        using (var context = db.NewContext())
        {
            var captures = context
                .Set<DelayedTradeFileCapture>()
                .OrderBy(row => row.FetchedAtUtc)
                .ToList();
            captures.Should().HaveCount(2);
            captures[1]
                .Rows.Should()
                .Be(69, "the ledger carries the row count of the file it already parsed");
            captures[1].SessionDate.Should().Be(new DateOnly(2026, 9, 15));
        }

        var third = await service.SettleSession(
            Lisbon,
            source,
            rederive: true,
            SettleNow.AddHours(9),
            CancellationToken.None
        );
        third.Outcome.Should().Be(DelayedTradeSettleOutcome.Rederived);
        source
            .Parses.Should()
            .BeGreaterThan(parsesAfterFirst, "a recheck re-derives even an unchanged file");
        third.Partition.RederivedCount.Should().Be(1);
        third.Partition.BarsInserted.Should().Be(0);
        using (var context = db.NewContext())
            context.Set<DelayedTradeImportPartition>().Should().ContainSingle();
    }

    // The feed answered both lines before the prints were read. Nothing is written, and the session is settled all the same:
    // left unmarked, it would be fetched and refused again on every pass.
    [Fact]
    public async Task Settle_WhereTheFeedHoldsEverySessionAsTraded_KeepsItsBarsAndMarksTheSession()
    {
        var db = new DelayedTradeDbFixture();
        var session = new DateOnly(2026, 9, 15);
        var lines = new[]
        {
            db.ListingOf(db.SeedListing("PHR", "PTPTC0AM0009")),
            db.ListingOf(db.SeedListing("EDP", "PTEDP0AM0009")),
        };
        db.SeedPrice(lines[0], session, close: 0.0892m, sourceTicker: "PHR", volume: 600_000);
        db.SeedPrice(lines[1], session, close: 4.62m, sourceTicker: "EDP", volume: 1_400);
        var service = Service(db);
        var source = new FixtureSource(TradesFixture.Lisbon());

        var settled = await service.SettleSession(
            Lisbon,
            source,
            rederive: false,
            SettleNow,
            CancellationToken.None
        );

        settled.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        settled.Partition.MatchedCount.Should().Be(2);
        settled.Partition.BarsInserted.Should().Be(0);
        settled.Partition.BarsOverwroteFeedBar.Should().Be(0);
        lines
            .Select(line => db.Prices(line.Id).Single())
            .Select(row => (row.SourceTicker, row.Close, row.Volume))
            .Should()
            .Equal(("PHR", 0.0892m, 600_000L), ("EDP", 4.62m, 1_400L));
        var again = await service.SettleSession(
            Lisbon,
            source,
            rederive: false,
            SettleNow.AddHours(1),
            CancellationToken.None
        );
        again.Outcome.Should().Be(DelayedTradeSettleOutcome.AlreadyImported);
    }

    // EDP's own venue bar is stale, and its listing changes while the file is read, so the locked one is refused. The feed's
    // PHR bar needs nothing, whether it is on the session's basis or left to the reconcile. Nothing is written, and the
    // session has to stay open for the pass that finds EDP as it was.
    [Theory]
    [InlineData(0.0892)]
    [InlineData(0.892)]
    public async Task Settle_WhereABarIsSkippedBesideKeptOnes_StaysOpenUntilAllMatchedBarsSettle(
        double feedClose
    )
    {
        var db = new DelayedTradeDbFixture();
        var (phr, edp) = SeedStaleVenueBar(db, (decimal)feedClose);
        var service = Service(db);
        var source = new FixtureSource(TradesFixture.Lisbon())
        {
            BeforeTheBars = () => SetActive(db, edp, false),
        };

        var first = await Settle(service, source, SettleNow);

        first.Outcome.Should().Be(DelayedTradeSettleOutcome.Refused);
        first.Partition.BarsSkippedIdentity.Should().Be(1);
        using (var context = db.NewContext())
            context.Set<DelayedTradeImportPartition>().Should().BeEmpty();
        SetActive(db, edp, true);

        var second = await Settle(service, source, SettleNow.AddHours(1));

        var sameBasis = feedClose == 0.0892;
        second
            .Outcome.Should()
            .Be(sameBasis ? DelayedTradeSettleOutcome.Imported : DelayedTradeSettleOutcome.Refused);
        second.Partition.BarsRederived.Should().Be(1);
        second.Partition.BarsSkippedBasis.Should().Be(sameBasis ? 0 : 1);
        db.Prices(edp.Id).Single().Close.Should().Be(4.61m);
        var kept = db.Prices(phr.Id).Single();
        (kept.SourceTicker, kept.Close).Should().Be(("PHR", (decimal)feedClose));
    }

    [Fact]
    public async Task Settle_WhereABarIsSkippedBesideAWrittenOne_RetriesWithoutForcingRederivation()
    {
        var db = new DelayedTradeDbFixture();
        var (phr, edp) = SeedStaleVenueBar(db, feedClose: null);
        var service = Service(db);
        var source = new FixtureSource(TradesFixture.Lisbon())
        {
            BeforeTheBars = () => SetActive(db, edp, false),
        };

        var first = await Settle(service, source, SettleNow);

        first.Outcome.Should().Be(DelayedTradeSettleOutcome.Refused);
        first.Partition.BarsInserted.Should().Be(1);
        first.Partition.BarsSkippedIdentity.Should().Be(1);
        using (var context = db.NewContext())
            context.Set<DelayedTradeImportPartition>().Should().BeEmpty();
        var written = db.Prices(phr.Id).Single();
        db.Prices(edp.Id).Single().Close.Should().Be(4.50m);
        SetActive(db, edp, true);

        var second = await Settle(service, source, SettleNow.AddHours(1));

        second.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        second.Partition.BarsInserted.Should().Be(0);
        second.Partition.BarsRederived.Should().Be(1);
        db.Prices(phr.Id).Single().Id.Should().Be(written.Id);
        db.Prices(edp.Id).Single().Close.Should().Be(4.61m);
    }

    private static Task<DelayedTradeSettleResult> Settle(
        DelayedTradeImportService service,
        FixtureSource source,
        DateTime now
    ) => service.SettleSession(Lisbon, source, rederive: false, now, CancellationToken.None);

    private static void SetActive(DelayedTradeDbFixture db, EquityListing listing, bool active)
    {
        using var context = db.NewContext();
        context.Set<EquityListing>().Single(row => row.Id == listing.Id).Active = active;
        context.SaveChanges();
    }

    private static (EquityListing Phr, EquityListing Edp) SeedStaleVenueBar(
        DelayedTradeDbFixture db,
        decimal? feedClose
    )
    {
        var session = new DateOnly(2026, 9, 15);
        var phr = db.ListingOf(db.SeedListing("PHR", "PTPTC0AM0009"));
        var edp = db.ListingOf(db.SeedListing("EDP", "PTEDP0AM0009"));
        if (feedClose is { } close)
            db.SeedPrice(phr, session, close, sourceTicker: "PHR", volume: 600_000);
        db.SeedPrice(edp, session, close: 4.50m, sourceTicker: "XLIS:PTEDP0AM0009");
        return (phr, edp);
    }

    private sealed class RecordingSink(bool read = true, bool fail = false)
        : IDelayedTradeSessionSink
    {
        public List<(DateOnly Session, DelayedTradeSettleOutcome Outcome)> Offers { get; } = [];
        public List<DelayedTradeSessionPrint> Prints { get; } = [];

        public async Task Accept(
            DelayedTradeSettledSession session,
            CancellationToken cancellationToken
        )
        {
            Offers.Add((session.SessionDate, session.Outcome));
            if (fail)
                throw new InvalidOperationException("the sink's own store is down");
            if (!read)
                return;
            Prints.Clear();
            Prints.AddRange(await session.ReadPrints(cancellationToken));
        }
    }

    private static DelayedTradeDbFixture LisbonWith(IDelayedTradeSessionSink sink)
    {
        var db =
            sink == null
                ? new DelayedTradeDbFixture()
                : new DelayedTradeDbFixture(services => services.AddSingleton(sink));
        db.SeedListing("PHR", "PTPTC0AM0009");
        db.SeedListing("EDP", "PTEDP0AM0009");
        db.SeedListing("RIZ", "PTRIZ0AM0009", mic: "ENXL");
        return db;
    }

    [Fact]
    public async Task Settle_OffersASinkThePrintsTheDailyBarsCounted()
    {
        var sink = new RecordingSink();
        var db = LisbonWith(sink);
        var session = new DateOnly(2026, 9, 15);

        var result = await Service(db)
            .SettleSession(
                Lisbon,
                new FixtureSource(TradesFixture.Lisbon()),
                rederive: false,
                SettleNow,
                CancellationToken.None
            );

        sink.Offers.Should().Equal((session, DelayedTradeSettleOutcome.Imported));
        var zone = DelayedTradeClock.Zone(Lisbon);
        sink.Prints.Should()
            .OnlyContain(row =>
                DelayedTradeSessionAggregator.SessionDate(row.Print.TradedAtUtc, zone) == session
            );
        sink.Prints.Should()
            .HaveCount(result.Partition.PrintCount - result.Partition.OutOfSessionCount);
        var byListing = sink.Prints.ToLookup(row => row.Listing.EquityListingId);
        byListing.Should().HaveCount(result.Partition.MatchedCount);
        foreach (var prints in byListing)
        {
            var bar = db.Prices(prints.Key).Single();
            ((long)Math.Floor(prints.Sum(row => row.Print.Quantity))).Should().Be(bar.Volume);
        }
        sink.Prints.Where(row => row.Listing.Ticker == "PHR")
            .Sum(row => row.Print.Quantity)
            .Should()
            .Be(677_437m);
    }

    [Fact]
    public async Task Settle_ParsesTheFileForASinkOnlyWhenItAsksForThePrints()
    {
        async Task<int> ParsesOverTwoPasses(RecordingSink sink)
        {
            var source = new FixtureSource(TradesFixture.Lisbon());
            var service = Service(LisbonWith(sink));
            await service.SettleSession(Lisbon, source, false, SettleNow, CancellationToken.None);
            await service.SettleSession(
                Lisbon,
                source,
                false,
                SettleNow.AddHours(1),
                CancellationToken.None
            );
            return source.Parses;
        }

        var withoutSink = await ParsesOverTwoPasses(null);

        (await ParsesOverTwoPasses(new RecordingSink(read: false))).Should().Be(withoutSink);
        (await ParsesOverTwoPasses(new RecordingSink())).Should().BeGreaterThan(withoutSink);
    }

    [Fact]
    public async Task Settle_WithAFailingSink_KeepsTheSettledSession()
    {
        var sink = new RecordingSink(fail: true);
        var db = LisbonWith(sink);

        var result = await Service(db)
            .SettleSession(
                Lisbon,
                new FixtureSource(TradesFixture.Lisbon()),
                rederive: false,
                SettleNow,
                CancellationToken.None
            );

        sink.Offers.Should().ContainSingle();
        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        result.Partition.BarsInserted.Should().Be(3);
        result.SinkFailures.Should().ContainSingle().Which.Sink.Should().Be(nameof(RecordingSink));
        using var context = db.NewContext();
        context.Set<DelayedTradeImportPartition>().Should().ContainSingle();
    }

    [Fact]
    public async Task Settle_WithASinkThatCannotBeBuilt_KeepsTheSettledSession()
    {
        var db = new DelayedTradeDbFixture(services =>
            services.AddScoped<IDelayedTradeSessionSink>(_ =>
                throw new InvalidOperationException("the sink's own dependency is missing")
            )
        );
        db.SeedListing("PHR", "PTPTC0AM0009");

        var result = await Service(db)
            .SettleSession(
                Lisbon,
                new FixtureSource(TradesFixture.Lisbon()),
                rederive: false,
                SettleNow,
                CancellationToken.None
            );

        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        result.SinkFailures.Should().ContainSingle();
        using var context = db.NewContext();
        context.Set<DelayedTradeImportPartition>().Should().ContainSingle();
    }

    [Fact]
    public async Task Settle_FindingTheSessionMarked_OffersItAgainWithTheSamePrints()
    {
        var sink = new RecordingSink();
        var db = LisbonWith(sink);
        var source = new FixtureSource(TradesFixture.Lisbon());
        var service = Service(db);
        var session = new DateOnly(2026, 9, 15);

        await service.SettleSession(Lisbon, source, false, SettleNow, CancellationToken.None);
        var first = sink.Prints.Select(row => (row.Listing.EquityListingId, row.Print)).ToList();
        await service.SettleSession(
            Lisbon,
            source,
            false,
            SettleNow.AddHours(1),
            CancellationToken.None
        );
        var again = sink.Prints.Select(row => (row.Listing.EquityListingId, row.Print)).ToList();
        await service.SettleSession(
            Lisbon,
            source,
            true,
            SettleNow.AddHours(9),
            CancellationToken.None
        );

        sink.Offers.Should()
            .Equal(
                (session, DelayedTradeSettleOutcome.Imported),
                (session, DelayedTradeSettleOutcome.AlreadyImported),
                (session, DelayedTradeSettleOutcome.Rederived)
            );
        again.Should().Equal(first);
        sink.Prints.Should().HaveCount(first.Count);
    }

    [Fact]
    public async Task Settle_WithNoMatchedListing_RefusesTheMarker()
    {
        var db = new DelayedTradeDbFixture();
        var service = Service(db);

        var result = await service.SettleSession(
            Lisbon,
            new FixtureSource(TradesFixture.Lisbon()),
            rederive: false,
            SettleNow,
            CancellationToken.None
        );

        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Refused);
        using var context = db.NewContext();
        context.Set<DelayedTradeImportPartition>().Should().BeEmpty();
        context
            .Set<DelayedTradeFileCapture>()
            .Should()
            .ContainSingle("the fetch is still evidence");
    }

    [Fact]
    public async Task Settle_BeforeTheSessionIsSettledLocally_WritesNothingAndRefuses()
    {
        var db = new DelayedTradeDbFixture();
        var pharol = db.SeedListing("PHR", "PTPTC0AM0009");
        var service = Service(db);

        // 22:00 UTC on the session day is 23:00 in Lisbon: the local date has not rolled.
        var result = await service.SettleSession(
            Lisbon,
            new FixtureSource(TradesFixture.Lisbon()),
            rederive: false,
            new DateTime(2026, 9, 15, 22, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        result
            .Outcome.Should()
            .Be(
                DelayedTradeSettleOutcome.Refused,
                "a session no bar of which landed is not settled"
            );
        result.Refusal.Should().StartWith("no bar landed: 1 unsettled");
        result.Partition.BarsUnsettled.Should().Be(1);
        db.Prices(db.ListingOf(pharol).Id).Should().BeEmpty();
        using var context = db.NewContext();
        context
            .Set<DelayedTradeImportPartition>()
            .Should()
            .BeEmpty("the next attempt retries the whole session");
    }

    [Fact]
    public async Task NoSession_RecordsTheCaptureOnly()
    {
        var db = new DelayedTradeDbFixture();
        db.SeedListing("PHR", "PTPTC0AM0009");
        var service = Service(db);

        var settle = await service.SettleSession(
            Lisbon,
            new FixtureSource(NoSession()),
            rederive: false,
            SettleNow,
            CancellationToken.None
        );
        var poll = await service.PollIntraday(
            Lisbon,
            new FixtureSource(NoSession()),
            SettleNow,
            CancellationToken.None
        );

        settle.Outcome.Should().Be(DelayedTradeSettleOutcome.NoSession);
        poll.Outcome.Should().Be(DelayedTradeIntradayOutcome.NoSession);
        using var context = db.NewContext();
        context
            .Set<DelayedTradeFileCapture>()
            .Should()
            .HaveCount(2)
            .And.OnlyContain(row => row.Outcome == DelayedTradeFetchOutcome.NoSession);
        context.Set<LatestDelayedTrade>().Should().BeEmpty();
    }

    [Fact]
    public async Task Intraday_UpsertsTheLatestPrint_DropsFreshPrints_AndNeverRegresses()
    {
        var db = new DelayedTradeDbFixture();
        var pharol = db.SeedListing("PHR", "PTPTC0AM0009");
        var service = Service(db);
        // Fetched at 15:45Z on the session day, so the 15:35:20Z auction cluster is younger than the 15-minute delay.
        var midSession = new DateTime(2026, 9, 15, 15, 45, 0, DateTimeKind.Utc);
        var source = new FixtureSource(
            TradesFixture.Lisbon(DelayedTradeWindow.CurrentSession, midSession)
        );

        var result = await service.PollIntraday(Lisbon, source, midSession, CancellationToken.None);

        result.Outcome.Should().Be(DelayedTradeIntradayOutcome.Updated);
        result.DroppedAsFresh.Should().BeGreaterThan(0);
        source.Fetches.Single().Window.Should().Be(DelayedTradeWindow.CurrentSession);
        LatestDelayedTrade row;
        using (var context = db.NewContext())
            row = context.Set<LatestDelayedTrade>().Single();
        row.EquityListingId.Should().Be(db.ListingOf(pharol).Id);
        row.SessionDate.Should().Be(new DateOnly(2026, 9, 15));
        row.LastTradedAtUtc.Should().BeBefore(midSession.AddMinutes(-15));
        row.IsSessionComplete.Should().BeFalse();
        row.SourceKey.Should().Be("euronext");
        row.MarketCode.Should().Be("euronext-lisbon");
        row.Currency.Should().Be("EUR");
        row.TermsUrl.Should().Be(EuronextDelayedTradeTerms.TermsUrl);
        row.SessionHigh.Should().Be(0.0899m);
        var partialVolume = row.Volume;

        // After the auction the whole session is older than the delay and the row completes.
        var afterClose = new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc);
        await service.PollIntraday(
            Lisbon,
            new FixtureSource(TradesFixture.Lisbon(DelayedTradeWindow.CurrentSession, afterClose)),
            afterClose,
            CancellationToken.None
        );
        using (var context = db.NewContext())
            row = context.Set<LatestDelayedTrade>().Single();
        row.IsSessionComplete.Should().BeTrue();
        row.LastPrice.Should().Be(0.0890m);
        row.Volume.Should().BeGreaterThan(partialVolume);
        row.LastTradedAtUtc.Should()
            .Be(new DateTime(2026, 9, 15, 15, 35, 20, 560, DateTimeKind.Utc).AddTicks(6220));

        // A stored newer session is never overwritten by an older file.
        using (var context = db.NewContext())
        {
            var stored = context.Set<LatestDelayedTrade>().Single();
            stored.SessionDate = new DateOnly(2026, 9, 17);
            stored.LastPrice = 1m;
            context.SaveChanges();
        }
        await service.PollIntraday(
            Lisbon,
            new FixtureSource(TradesFixture.Lisbon(DelayedTradeWindow.CurrentSession, afterClose)),
            afterClose,
            CancellationToken.None
        );
        using (var context = db.NewContext())
            context.Set<LatestDelayedTrade>().Single().LastPrice.Should().Be(1m);
    }

    private static LatestDelayedTrade Reading(Guid listingId, string isin, DateOnly session) =>
        new()
        {
            EquityListingId = listingId,
            Isin = isin,
            Mic = "XLIS",
            Currency = "EUR",
            SourceKey = "euronext",
            MarketCode = "euronext-lisbon",
            SessionDate = session,
            LastPrice = 9.99m,
            SessionOpen = 9.99m,
            SessionHigh = 9.99m,
            SessionLow = 9.99m,
            SourceUrl = "https://example.com/earlier-poll",
            TermsUrl = EuronextDelayedTradeTerms.TermsUrl,
        };

    // An earlier poll's reading of a line the file no longer prices rested on prints the venue has since cancelled:
    // it is withdrawn, so a cancelled trade never stands as the last price. A reading of another session stays.
    [Fact]
    public async Task Intraday_AReadingOfTheSessionTheFileNoLongerPrices_IsWithdrawn()
    {
        var db = new DelayedTradeDbFixture();
        var pharol = db.SeedListing("PHR", "PTPTC0AM0009");
        var cancelled = db.SeedListing("CNC", "PTCNC0AM0001");
        var older = db.SeedListing("OLD", "PTOLD0AM0001");
        using (var context = db.NewContext())
        {
            context.Add(
                Reading(db.ListingOf(cancelled).Id, "PTCNC0AM0001", new DateOnly(2026, 9, 15))
            );
            context.Add(Reading(db.ListingOf(older).Id, "PTOLD0AM0001", new DateOnly(2026, 9, 14)));
            context.SaveChanges();
        }
        var afterClose = new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc);

        await Service(db)
            .PollIntraday(
                Lisbon,
                new FixtureSource(
                    TradesFixture.Lisbon(DelayedTradeWindow.CurrentSession, afterClose)
                ),
                afterClose,
                CancellationToken.None
            );

        using var check = db.NewContext();
        check
            .Set<LatestDelayedTrade>()
            .Select(row => row.EquityListingId)
            .Should()
            .BeEquivalentTo([db.ListingOf(pharol).Id, db.ListingOf(older).Id]);
    }

    [Fact]
    public async Task PruneCaptures_DropsOnlyRowsPastRetention()
    {
        var db = new DelayedTradeDbFixture();
        db.SeedListing("PHR", "PTPTC0AM0009");
        var service = Service(db, new DelayedTradeScraperOptions { CaptureRetentionDays = 90 });
        await service.SettleSession(
            Lisbon,
            new FixtureSource(NoSession()),
            rederive: false,
            SettleNow,
            CancellationToken.None
        );

        (await service.PruneCaptures(SettleNow.AddDays(89), CancellationToken.None)).Should().Be(0);
        (await service.PruneCaptures(SettleNow.AddDays(91), CancellationToken.None)).Should().Be(1);
    }

    // The Amsterdam excerpts' lines: a share in the equities file; in the funds file a note Amsterdam quotes in dollars,
    // one fund quoted in euros on XAMS and in dollars on XAMC, and a fund whose line is not verified.
    private sealed record AmsterdamLines(
        EquityIssuer Share,
        EquityIssuer Note,
        EquityIssuer EuroFund,
        EquityIssuer DollarFund,
        EquityIssuer Unverified
    );

    private static AmsterdamLines SeedAmsterdam(DelayedTradeDbFixture db) =>
        new(
            db.SeedListing("HYDRA", "NL0009391242", mic: "XAMS", country: "NL"),
            db.SeedListing("VBTC", "DE000A28M8D0", mic: "XAMC", country: "NL", currency: "USD"),
            db.SeedListing("NAQS", "IE0001ZFMLN7", mic: "XAMS", country: "NL"),
            db.SeedListing("NASQ", "IE0001ZFMLN7", mic: "XAMC", country: "NL", currency: "USD"),
            db.SeedListing(
                "ESCE",
                "IE0000N55FP4",
                mic: "XAMS",
                country: "NL",
                state: EquityIdentityState.Legacy
            )
        );

    [Fact]
    public async Task Settle_TheFundsFileBesideTheEquitiesFile_BarsAFundAndANoteOnTheirOwnLines()
    {
        var db = new DelayedTradeDbFixture();
        var lines = SeedAmsterdam(db);
        var file = TradesFixture.Amsterdam();
        var source = new FixtureSource(file);
        var service = Service(db);

        var result = await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt,
            CancellationToken.None
        );

        var session = new DateOnly(2026, 12, 8);
        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        result.SessionDate.Should().Be(session);
        var share = db.Prices(db.ListingOf(lines.Share).Id).Single();
        share.Close.Should().Be(191m);
        share.Volume.Should().Be(93L);
        share.SourceTicker.Should().Be("XAMS:NL0009391242");
        // The note keeps the dollar unit its line is quoted in.
        var note = db.Prices(db.ListingOf(lines.Note).Id).Single();
        note.Date.Should().Be(session);
        (note.Open, note.High, note.Low, note.Close)
            .Should()
            .Be((24.952m, 25.09m, 24.848m, 24.928m));
        note.Volume.Should().Be(9_409L);
        note.SourceTicker.Should().Be("XAMC:DE000A28M8D0");
        // One fund, two venues: each line takes only the prints of its own venue and currency.
        var euroFund = db.Prices(db.ListingOf(lines.EuroFund).Id).Single();
        euroFund.Close.Should().Be(6.14m);
        euroFund.Volume.Should().Be(2_351L);
        euroFund.SourceTicker.Should().Be("XAMS:IE0001ZFMLN7");
        var dollarFund = db.Prices(db.ListingOf(lines.DollarFund).Id).Single();
        dollarFund.Close.Should().Be(6.735m);
        dollarFund.Volume.Should().Be(3_206L);
        dollarFund.SourceTicker.Should().Be("XAMC:IE0001ZFMLN7");
        db.Prices(db.ListingOf(lines.Unverified).Id).Should().BeEmpty();

        var partition = result.Partition;
        partition.MatchedCount.Should().Be(4);
        partition.BarsInserted.Should().Be(4);
        partition
            .UnmatchedCount.Should()
            .Be(2, "the unverified fund and the line no directory lists");
        partition.CurrencyMismatchCount.Should().Be(0);
        partition.SourceUrl.Should().Be(file.SourceUrl);
        partition.FileSha256.Should().Be(file.SessionSha256);
        partition.FileBytes.Should().Be(file.SessionBytes);
        using (var context = db.NewContext())
        {
            var captures = context
                .Set<DelayedTradeFileCapture>()
                .OrderBy(capture => capture.SourceUrl)
                .ToList();
            captures
                .Select(capture => (capture.SourceUrl, capture.Rows, capture.SessionDate))
                .Should()
                .Equal(
                    (file.SourceUrl, 8, (DateOnly?)session),
                    (file.Companions[0].SourceUrl, 56, (DateOnly?)session)
                );
            captures.Select(capture => capture.Sha256).Should().OnlyHaveUniqueItems();
        }

        // The same files again: nothing new to parse, and the session stays marked once.
        var parses = source.Parses;
        var again = await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt.AddHours(1),
            CancellationToken.None
        );
        again.Outcome.Should().Be(DelayedTradeSettleOutcome.AlreadyImported);
        source.Parses.Should().Be(parses);
        using (var context = db.NewContext())
        {
            context.Set<DelayedTradeImportPartition>().Should().ContainSingle();
            context
                .Set<DelayedTradeFileCapture>()
                .Where(capture => capture.SourceUrl == file.Companions[0].SourceUrl)
                .Should()
                .HaveCount(2)
                .And.OnlyContain(capture => capture.Rows == 56);
        }
    }

    [Fact]
    public async Task Settle_AFundsFileThatChanged_IsReadAgain()
    {
        var db = new DelayedTradeDbFixture();
        SeedAmsterdam(db);
        var service = Service(db);
        await service.SettleSession(
            Amsterdam,
            new FixtureSource(TradesFixture.Amsterdam(fundsServed: false)),
            rederive: false,
            TradesFixture.AmsterdamFetchedAt,
            CancellationToken.None
        );
        var source = new FixtureSource(TradesFixture.Amsterdam());

        await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt.AddHours(1),
            CancellationToken.None
        );

        source.Parses.Should().BeGreaterThan(0, "the equities file alone is unchanged");
    }

    [Fact]
    public async Task Settle_AFundsFileNotServed_SettlesTheShares()
    {
        var db = new DelayedTradeDbFixture();
        var lines = SeedAmsterdam(db);
        var file = TradesFixture.Amsterdam(fundsServed: false);

        var result = await Service(db)
            .SettleSession(
                Amsterdam,
                new FixtureSource(file),
                rederive: false,
                TradesFixture.AmsterdamFetchedAt,
                CancellationToken.None
            );

        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        result.Partition.MatchedCount.Should().Be(1);
        db.Prices(db.ListingOf(lines.Share).Id).Should().ContainSingle();
        db.Prices(db.ListingOf(lines.Note).Id).Should().BeEmpty();
        using var context = db.NewContext();
        var funds = context
            .Set<DelayedTradeFileCapture>()
            .Single(capture => capture.SourceUrl == file.Companions[0].SourceUrl);
        funds.Outcome.Should().Be(DelayedTradeFetchOutcome.NoSession);
        funds.SessionDate.Should().BeNull();
        funds.Rows.Should().Be(0);
    }

    [Fact]
    public async Task Settle_OffersASinkTheFundsFilesPrintsWithTheShares()
    {
        var sink = new RecordingSink();
        var db = new DelayedTradeDbFixture(services =>
            services.AddSingleton<IDelayedTradeSessionSink>(sink)
        );
        SeedAmsterdam(db);

        await Service(db)
            .SettleSession(
                Amsterdam,
                new FixtureSource(TradesFixture.Amsterdam()),
                rederive: false,
                TradesFixture.AmsterdamFetchedAt,
                CancellationToken.None
            );

        sink.Prints.GroupBy(row => row.Listing.Ticker)
            .ToDictionary(group => group.Key, group => group.Count())
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, int>
                {
                    ["HYDRA"] = 8,
                    ["VBTC"] = 20,
                    ["NAQS"] = 10,
                    ["NASQ"] = 12,
                }
            );
    }

    [Fact]
    public async Task Intraday_AFundAndANoteTakeDelayedReadingsFromTheFundsFile()
    {
        var db = new DelayedTradeDbFixture();
        var lines = SeedAmsterdam(db);
        var afterClose = new DateTime(2026, 12, 8, 17, 30, 0, DateTimeKind.Utc);
        var file = TradesFixture.Amsterdam(DelayedTradeWindow.CurrentSession, afterClose);

        var result = await Service(db)
            .PollIntraday(Amsterdam, new FixtureSource(file), afterClose, CancellationToken.None);

        result.Outcome.Should().Be(DelayedTradeIntradayOutcome.Updated);
        using var context = db.NewContext();
        var readings = context.Set<LatestDelayedTrade>().ToDictionary(row => row.EquityListingId);
        readings.Should().HaveCount(4, "the unverified fund and the unlisted line take none");
        var note = readings[db.ListingOf(lines.Note).Id];
        note.Currency.Should().Be("USD");
        note.LastPrice.Should().Be(24.928m);
        note.SessionHigh.Should().Be(25.09m);
        note.Volume.Should().Be(9_409L);
        note.SessionDate.Should().Be(new DateOnly(2026, 12, 8));
        note.IsSessionComplete.Should().BeTrue();
        note.SourceUrl.Should().Be(file.Companions[0].SourceUrl, "the funds file printed it");
        note.FileSha256.Should().Be(file.Companions[0].Sha256);
        readings[db.ListingOf(lines.EuroFund).Id].Currency.Should().Be("EUR");
        readings[db.ListingOf(lines.EuroFund).Id].LastPrice.Should().Be(6.14m);
        readings[db.ListingOf(lines.DollarFund).Id].Currency.Should().Be("USD");
        readings[db.ListingOf(lines.DollarFund).Id].LastPrice.Should().Be(6.735m);
        var share = readings[db.ListingOf(lines.Share).Id];
        share.LastPrice.Should().Be(191m);
        share.SourceUrl.Should().Be(file.SourceUrl);
        context
            .Set<DelayedTradeFileCapture>()
            .Should()
            .HaveCount(2)
            .And.OnlyContain(capture =>
                capture.Window == DelayedTradeWindow.CurrentSession
                && capture.SessionDate == new DateOnly(2026, 12, 8)
            );
    }

    [Fact]
    public void SessionDateOf_IsTheDateMostPriceFormingPrintsFallOn()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");
        var prints = new[]
        {
            DelayedTradePrintFilterTests.Print(
                tradedAt: new DateTime(2026, 9, 15, 10, 0, 0, DateTimeKind.Utc),
                tradeId: "A"
            ),
            DelayedTradePrintFilterTests.Print(
                tradedAt: new DateTime(2026, 9, 15, 11, 0, 0, DateTimeKind.Utc),
                tradeId: "B"
            ),
            DelayedTradePrintFilterTests.Print(
                tradedAt: new DateTime(2026, 9, 14, 11, 0, 0, DateTimeKind.Utc),
                tradeId: "C"
            ),
        };
        var aggregation =
            Equibles.DelayedTrades.BusinessLogic.Sessions.DelayedTradeSessionAggregator.Aggregate(
                prints,
                zone
            );
        DelayedTradeImportService.SessionDateOf(aggregation).Should().Be(new DateOnly(2026, 9, 15));
    }
}
