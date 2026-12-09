using System.Net;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Xetra.DelayedTrades;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract, on the recorded Xetra session of 2026-12-07: the intraday poll reads only the parts whose minute is
/// older than the delay and that no capture names yet, at most a batch a poll, so a restart or a long gap resumes
/// where the last save left off and reads no part twice; folded readings equal the whole session's figures, volume
/// printed before a line's first price included; a correction of an earlier print re-reads the session from the
/// kept parts; the settle reads the previous session whole, fetching only the parts the poll never read.
/// </summary>
public class DelayedTradeImportPartsTests : IDisposable
{
    private static readonly EquityMarket Xetra = EquityMarketCatalog.TryGet("xetra");
    private readonly string _cache = Path.Combine(
        Path.GetTempPath(),
        $"xetra-parts-test-{Guid.NewGuid():N}"
    );

    public void Dispose()
    {
        if (System.IO.Directory.Exists(_cache))
            System.IO.Directory.Delete(_cache, recursive: true);
    }

    private static DateTime Utc(int hour, int minute, int day = 7) =>
        new(2026, 12, day, hour, minute, 0, DateTimeKind.Utc);

    private DelayedTradeImportService Service(DelayedTradeDbFixture db, int maxPartsPerPoll = 60) =>
        new(
            db.ScopeFactory,
            new DelayedTradeBarWriter(db.ScopeFactory, NullLogger<DelayedTradeBarWriter>.Instance),
            Microsoft.Extensions.Options.Options.Create(
                new DelayedTradeScraperOptions
                {
                    MaxPartsPerPoll = maxPartsPerPoll,
                    PartCacheDirectory = _cache,
                }
            ),
            NullLogger<DelayedTradeImportService>.Instance
        );

    private static XetraDelayedTradeSource Source(XetraServiceHandler handler, DateTime now) =>
        new(new HttpClient(handler), new RecordingRateLimiter(), new FixedClock(now));

    private static XetraServiceHandler Recorded() =>
        new(XetraFixture.ExcerptListing(), XetraFixture.Excerpt);

    // The seven lines of the excerpt, as the directory holds them: one verified XETR listing each, in euros.
    private static (DelayedTradeDbFixture Db, Dictionary<string, Guid> Listings) Seed(
        Action<IServiceCollection> configure = null
    )
    {
        var db = new DelayedTradeDbFixture(configure);
        var listings = new Dictionary<string, Guid>();
        foreach (
            var (ticker, isin) in new[]
            {
                ("SAP", "DE0007164600"),
                ("EUNL", "IE00B4L5Y983"),
                ("4GLD", "DE000A0S9GB0"),
                ("2BTC", "CH0454664001"),
                ("PRAB", "LU2233156582"),
                ("2GB", "DE000A0HL8N9"),
                ("HLE", "DE000A13SX22"),
            }
        )
            listings[ticker] = db.ListingOf(
                db.SeedListing(ticker, isin, mic: "XETR", country: "DE")
            ).Id;
        return (db, listings);
    }

    private static Dictionary<Guid, LatestDelayedTrade> Readings(DelayedTradeDbFixture db)
    {
        using var context = db.NewContext();
        return context.Set<LatestDelayedTrade>().ToDictionary(row => row.EquityListingId);
    }

    private static List<DelayedTradeFileCapture> Captures(DelayedTradeDbFixture db)
    {
        using var context = db.NewContext();
        return context.Set<DelayedTradeFileCapture>().OrderBy(row => row.SourceUrl).ToList();
    }

    private static List<DelayedTradePendingVolume> Pending(DelayedTradeDbFixture db)
    {
        using var context = db.NewContext();
        return context.Set<DelayedTradePendingVolume>().ToList();
    }

    // The whole-session figures of the recorded excerpt through 16:49 UTC, worked out from its rows apart from
    // this lane: only EUR prints with a size, only unflagged order-book prints form the price.
    private static void ShouldHoldTheSessionThrough1649(
        Dictionary<Guid, LatestDelayedTrade> readings,
        Dictionary<string, Guid> listings
    )
    {
        var sap = readings[listings["SAP"]];
        sap.SessionDate.Should().Be(XetraFixture.Session);
        sap.SessionOpen.Should().Be(189.36m);
        sap.SessionHigh.Should().Be(190.88m);
        sap.SessionLow.Should().Be(189m);
        sap.LastPrice.Should().Be(189.22m);
        sap.LastQuantity.Should().Be(2m);
        sap.LastTradedAtUtc.Should()
            .Be(new DateTime(2026, 12, 7, 16, 36, 37, DateTimeKind.Utc).AddTicks(4623200));
        sap.Volume.Should().Be(555_050);
        sap.LitVolume.Should().Be(551_531);
        sap.PrintCount.Should().Be(490);
        sap.IsSessionComplete.Should().BeTrue();
        sap.Mic.Should().Be("XETR");
        sap.SourceKey.Should().Be("xetra");
        sap.MarketCode.Should().Be("xetra");
        sap.TermsUrl.Should().Be(XetraDelayedTradeTerms.TermsUrl);

        var eunl = readings[listings["EUNL"]];
        eunl.LastPrice.Should().Be(127.75m);
        eunl.SessionOpen.Should().Be(129.08m);
        eunl.Volume.Should().Be(122_433, "the 36 retail fills before the open count");
        eunl.PrintCount.Should().Be(76);

        var bitcoin = readings[listings["2BTC"]];
        bitcoin
            .LastPrice.Should()
            .Be(14.311m, "the USD prints of the same ISIN never price the EUR line");
        bitcoin.Volume.Should().Be(38_363, "a retail fill held pending from 08:00 local counts");
        bitcoin.PrintCount.Should().Be(52);

        readings[listings["4GLD"]].LastPrice.Should().Be(111.21m);
        readings[listings["4GLD"]].Volume.Should().Be(18_845);
        readings[listings["PRAB"]].LastPrice.Should().Be(21.886m);
        readings[listings["PRAB"]]
            .Volume.Should()
            .Be(10_497, "the request for quote counts in volume only");
        readings[listings["PRAB"]].LitVolume.Should().Be(5_284);
        readings[listings["2GB"]].LastPrice.Should().Be(43.04m);
        readings[listings["2GB"]].Volume.Should().Be(17_055);
        readings[listings["HLE"]].LastPrice.Should().Be(65.1m);
        readings[listings["HLE"]]
            .Volume.Should()
            .Be(1_323, "a zero-quantity print counts for nothing");
        readings.Should().HaveCount(7);
    }

    [Fact]
    public async Task Intraday_ReadsEachPartOnceTheDelayPassed_AndFoldsTheSession()
    {
        var (db, listings) = Seed();
        var handler = Recorded();
        var service = Service(db);

        // 07:20 UTC: the five retail minutes from 07:00 are older than 15 minutes; nothing has a price yet.
        var early = await service.PollIntraday(
            Xetra,
            Source(handler, Utc(7, 20)),
            Utc(7, 20),
            CancellationToken.None
        );

        early.Outcome.Should().Be(DelayedTradeIntradayOutcome.NothingMatched);
        early.SessionDate.Should().Be(XetraFixture.Session);
        Readings(db).Should().BeEmpty();
        Captures(db)
            .Should()
            .HaveCount(5)
            .And.OnlyContain(row =>
                row.Window == DelayedTradeWindow.CurrentSession
                && row.SessionDate == XetraFixture.Session
                && row.Outcome == DelayedTradeFetchOutcome.Served
            );
        Pending(db)
            .Single(row => row.EquityListingId == listings["EUNL"])
            .Volume.Should()
            .Be(15_036);

        // 08:21 UTC: the opening minutes give the lines their first prices and take the held volume.
        var open = await service.PollIntraday(
            Xetra,
            Source(handler, Utc(8, 21)),
            Utc(8, 21),
            CancellationToken.None
        );

        open.Outcome.Should().Be(DelayedTradeIntradayOutcome.Updated);
        var readings = Readings(db);
        readings[listings["SAP"]].SessionOpen.Should().Be(189.36m);
        readings[listings["SAP"]].LastPrice.Should().Be(189.5m);
        readings[listings["SAP"]].Volume.Should().Be(43_366);
        readings[listings["SAP"]].IsSessionComplete.Should().BeFalse();
        readings[listings["EUNL"]].Volume.Should().Be(105_385);
        Pending(db).Select(row => row.EquityListingId).Should().Equal(listings["2BTC"]);

        // Nothing new is older than the delay: the poll reads the listing and nothing else.
        var requests = handler.Requests.Count;
        var idle = await service.PollIntraday(
            Xetra,
            Source(handler, Utc(8, 21)),
            Utc(8, 21),
            CancellationToken.None
        );
        idle.Outcome.Should().Be(DelayedTradeIntradayOutcome.NothingMatched);
        handler.Requests.Should().HaveCount(requests + 1);

        // 17:10 UTC: every part through 16:49 is read; the session is complete past the trade-at-close.
        await service.PollIntraday(
            Xetra,
            Source(handler, Utc(17, 10)),
            Utc(17, 10),
            CancellationToken.None
        );

        ShouldHoldTheSessionThrough1649(Readings(db), listings);
        Pending(db).Should().BeEmpty();
        Captures(db).Should().HaveCount(39, "every part but the evening one at 19:05");
        foreach (var name in XetraFixture.ExcerptNames().Where(name => !name.Contains("T19_05")))
            handler.DownloadsOf(name).Should().Be(1, name);
    }

    [Fact]
    public async Task Intraday_AfterRestartsAndAGap_ResumesFromTheLedger_AndReadsNoPartTwice()
    {
        var (db, listings) = Seed();
        var handler = Recorded();
        var polls = 0;

        // The worker was down all day: from 17:10 UTC each poll, a fresh service as after a restart, reads seven parts.
        var captured = -1;
        while (Captures(db).Count != captured)
        {
            captured = Captures(db).Count;
            await Service(db, maxPartsPerPoll: 7)
                .PollIntraday(
                    Xetra,
                    Source(handler, Utc(17, 10)),
                    Utc(17, 10),
                    CancellationToken.None
                );
            polls++;
        }

        polls.Should().Be(7, "39 parts at seven a poll, then one poll that finds nothing new");
        ShouldHoldTheSessionThrough1649(Readings(db), listings);
        foreach (var name in XetraFixture.ExcerptNames().Where(name => !name.Contains("T19_05")))
            handler.DownloadsOf(name).Should().Be(1, name);
    }

    [Fact]
    public async Task Intraday_APartThatFails_EndsTheBatchBeforeIt_AndTheNextPollResumesThere()
    {
        var (db, listings) = Seed();
        var handler = Recorded();
        var failing = "DETR-posttrade-2026-12-07T08_02.json.gz";
        handler.StorageFailures[failing] = new Queue<HttpStatusCode>(
            Enumerable.Repeat(HttpStatusCode.Forbidden, 4)
        );
        var service = Service(db);

        await service.PollIntraday(
            Xetra,
            Source(handler, Utc(8, 21)),
            Utc(8, 21),
            CancellationToken.None
        );

        Captures(db).Should().HaveCount(7, "07:00 to 08:01 landed and 08:02 did not");
        Captures(db).Should().NotContain(row => row.SourceUrl.EndsWith(failing));

        await service.PollIntraday(
            Xetra,
            Source(handler, Utc(8, 22)),
            Utc(8, 22),
            CancellationToken.None
        );

        Captures(db).Should().HaveCount(11);
        Readings(db)[listings["SAP"]].Volume.Should().Be(43_366);
        Readings(db)[listings["SAP"]].LastPrice.Should().Be(189.5m);
    }

    // No recorded session holds a cancellation, so the three parts here are synthetic rows under real part names.
    [Fact]
    public async Task Intraday_ACancellationOfAnEarlierPrint_ReadsTheSessionAgainFromTheKeptParts()
    {
        var (db, listings) = Seed();
        var at = Utc(10, 0);
        var parts = new Dictionary<string, byte[]>
        {
            [XetraFixture.PartName(XetraFixture.Session, 10, 0)] = XetraFixture.Gzip(
                string.Join(
                    '\n',
                    XetraFixture.Row("SYNTH-1", at.AddSeconds(10), price: 190m, quantity: 10m),
                    XetraFixture.Row("SYNTH-2", at.AddSeconds(20), price: 191m, quantity: 5m),
                    XetraFixture.Row(
                        "SYNTH-3",
                        at.AddSeconds(30),
                        price: 128m,
                        quantity: 7m,
                        isin: "IE00B4L5Y983"
                    )
                ) + "\n"
            ),
            [XetraFixture.PartName(XetraFixture.Session, 10, 1)] = XetraFixture.Gzip(
                XetraFixture.Row(
                    "SYNTH-4",
                    at.AddSeconds(70),
                    price: 191.5m,
                    quantity: 3m,
                    tradingSystem: "RETL"
                ) + "\n"
            ),
            [XetraFixture.PartName(XetraFixture.Session, 10, 2)] = XetraFixture.Gzip(
                string.Join(
                    '\n',
                    XetraFixture.Row(
                        "SYNTH-2",
                        at.AddSeconds(20),
                        price: 191m,
                        quantity: 5m,
                        flags: "CANC",
                        publishedAt: at.AddSeconds(125)
                    ),
                    XetraFixture.Row(
                        "SYNTH-3",
                        at.AddSeconds(30),
                        price: 128m,
                        quantity: 7m,
                        isin: "IE00B4L5Y983",
                        flags: "CANC",
                        publishedAt: at.AddSeconds(126)
                    ),
                    XetraFixture.Row(
                        "SYNTH-9",
                        at.AddSeconds(40),
                        isin: "XS0000000009",
                        flags: "CANC",
                        publishedAt: at.AddSeconds(127)
                    )
                ) + "\n"
            ),
        };
        var handler = new XetraServiceHandler(
            XetraFixture.ListingOf(parts.ContainsKey),
            name => parts[name]
        );
        var service = Service(db);

        await service.PollIntraday(
            Xetra,
            Source(handler, Utc(10, 17)),
            Utc(10, 17),
            CancellationToken.None
        );
        var before = Readings(db);
        before[listings["SAP"]].LastPrice.Should().Be(191m);
        before[listings["SAP"]].Volume.Should().Be(18);
        before[listings["EUNL"]].LastPrice.Should().Be(128m);

        await service.PollIntraday(
            Xetra,
            Source(handler, Utc(10, 18)),
            Utc(10, 18),
            CancellationToken.None
        );

        var after = Readings(db);
        after[listings["SAP"]].LastPrice.Should().Be(190m, "the cancelled 191 never stands");
        after[listings["SAP"]].SessionHigh.Should().Be(190m);
        after[listings["SAP"]].Volume.Should().Be(13);
        after
            .Should()
            .NotContainKey(listings["EUNL"], "its only price-forming print was cancelled");
        Captures(db).Should().HaveCount(3);
        foreach (var name in parts.Keys)
            handler.DownloadsOf(name).Should().Be(1, "the re-read takes the parts kept on disk");
    }

    [Fact]
    public async Task Intraday_ACancellationOfAnUnlistedLine_IsFoldedWithoutARead()
    {
        var (db, listings) = Seed();
        var at = Utc(10, 0);
        var parts = new Dictionary<string, byte[]>
        {
            [XetraFixture.PartName(XetraFixture.Session, 10, 0)] = XetraFixture.Gzip(
                XetraFixture.Row("SYNTH-1", at.AddSeconds(10), price: 190m) + "\n"
            ),
            [XetraFixture.PartName(XetraFixture.Session, 10, 1)] = XetraFixture.Gzip(
                XetraFixture.Row("SYNTH-9", at.AddSeconds(5), isin: "XS0000000009", flags: "CANC")
                    + "\n"
            ),
        };
        var handler = new XetraServiceHandler(
            XetraFixture.ListingOf(parts.ContainsKey),
            name => parts[name]
        );
        var service = Service(db);
        await service.PollIntraday(
            Xetra,
            Source(handler, Utc(10, 16)),
            Utc(10, 16),
            CancellationToken.None
        );
        var cache = System.IO.Directory.GetFiles(_cache, "*", SearchOption.AllDirectories);
        foreach (var file in cache)
            File.Delete(file);

        await service.PollIntraday(
            Xetra,
            Source(handler, Utc(10, 17)),
            Utc(10, 17),
            CancellationToken.None
        );

        handler.DownloadsOf(XetraFixture.PartName(XetraFixture.Session, 10, 0)).Should().Be(1);
        Readings(db)[listings["SAP"]].LastPrice.Should().Be(190m);
    }

    [Fact]
    public async Task Intraday_WithNoPartOfToday_IsNoSession()
    {
        var (db, _) = Seed();
        var handler = Recorded();

        var result = await Service(db)
            .PollIntraday(
                Xetra,
                Source(handler, Utc(8, 0, day: 8)),
                Utc(8, 0, day: 8),
                CancellationToken.None
            );

        result.Outcome.Should().Be(DelayedTradeIntradayOutcome.NoSession);
        Captures(db)
            .Should()
            .ContainSingle()
            .Which.Outcome.Should()
            .Be(DelayedTradeFetchOutcome.NoSession);
    }

    private sealed class ReadingSink : IDelayedTradeSessionSink
    {
        public List<DelayedTradeSessionPrint> Prints { get; } = [];

        public async Task Accept(
            DelayedTradeSettledSession session,
            CancellationToken cancellationToken
        )
        {
            Prints.Clear();
            Prints.AddRange(await session.ReadPrints(cancellationToken));
        }
    }

    [Fact]
    public async Task Settle_ReadsThePreviousSessionWhole_TakingThePartsThePollRead()
    {
        var sink = new ReadingSink();
        var (db, listings) = Seed(services =>
            services.AddSingleton<IDelayedTradeSessionSink>(sink)
        );
        var handler = Recorded();
        var service = Service(db);
        await service.PollIntraday(
            Xetra,
            Source(handler, Utc(17, 10)),
            Utc(17, 10),
            CancellationToken.None
        );
        var settleAt = Utc(0, 40, day: 8);

        var first = await service.SettleSession(
            Xetra,
            Source(handler, settleAt),
            false,
            settleAt,
            CancellationToken.None
        );

        first.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        first.SessionDate.Should().Be(XetraFixture.Session);
        foreach (var name in XetraFixture.ExcerptNames())
            handler
                .DownloadsOf(name)
                .Should()
                .Be(1, $"{name} is fetched once, by the poll or by the settle");
        var sap = db.Prices(listings["SAP"]).Single();
        sap.Date.Should().Be(XetraFixture.Session);
        sap.Close.Should().Be(189.22m);
        sap.Open.Should().Be(189.36m);
        sap.Volume.Should().Be(555_050);
        db.Prices(listings["4GLD"])
            .Single()
            .Volume.Should()
            .Be(18_895, "the evening retail fill counts in the day");
        first.Partition.MatchedCount.Should().Be(7);
        first
            .Partition.CurrencyMismatchCount.Should()
            .BeGreaterThan(0, "the USD prints of the EUR line");
        sink.Prints.Should().HaveCount(first.Partition.PrintCount);

        // Marked: the next settle offers the sink the same prints from the kept parts, fetching only the part
        // the poll never read.
        var requests = handler.Requests.Count;
        var again = await service.SettleSession(
            Xetra,
            Source(handler, settleAt.AddHours(1)),
            false,
            settleAt.AddHours(1),
            CancellationToken.None
        );

        again.Outcome.Should().Be(DelayedTradeSettleOutcome.AlreadyImported);
        sink.Prints.Should().HaveCount(first.Partition.PrintCount);
        handler
            .Requests.Should()
            .HaveCount(requests + 3, "the listing and the 19:05 part's redirect and download");
    }

    [Fact]
    public async Task Settle_AfterARestartThatLostTheKeptParts_FetchesThemAgain()
    {
        var (db, listings) = Seed();
        var handler = Recorded();
        await Service(db)
            .PollIntraday(Xetra, Source(handler, Utc(17, 10)), Utc(17, 10), CancellationToken.None);
        System.IO.Directory.Delete(_cache, recursive: true);
        var settleAt = Utc(0, 40, day: 8);

        var result = await Service(db)
            .SettleSession(
                Xetra,
                Source(handler, settleAt),
                false,
                settleAt,
                CancellationToken.None
            );

        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        db.Prices(listings["SAP"]).Single().Volume.Should().Be(555_050);
        handler.DownloadsOf("DETR-posttrade-2026-12-07T08_00.json.gz").Should().Be(2);
    }

    [Fact]
    public async Task Settle_ASessionWithoutATrade_IsReadOnce()
    {
        var (db, _) = Seed();
        var name = XetraFixture.PartName(XetraFixture.Session, 0, 0);
        var handler = new XetraServiceHandler(
            XetraFixture.ListingOf(listed => listed == name),
            _ => XetraFixture.Bytes(XetraFixture.EmptyPart)
        );
        var settleAt = Utc(0, 40, day: 8);

        var first = await Service(db)
            .SettleSession(
                Xetra,
                Source(handler, settleAt),
                false,
                settleAt,
                CancellationToken.None
            );
        var second = await Service(db)
            .SettleSession(
                Xetra,
                Source(handler, settleAt.AddHours(1)),
                false,
                settleAt.AddHours(1),
                CancellationToken.None
            );

        first.Outcome.Should().Be(DelayedTradeSettleOutcome.NoSession);
        first.SessionDate.Should().Be(XetraFixture.Session);
        second.Outcome.Should().Be(DelayedTradeSettleOutcome.NoSession);
        handler.DownloadsOf(name).Should().Be(1);
        using var context = db.NewContext();
        context.Set<DelayedTradeImportPartition>().Should().BeEmpty();
    }
}
