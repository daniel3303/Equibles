using System.Globalization;
using System.Net;
using Equibles.DelayedTrades.BusinessLogic;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.Data.Models;
using Equibles.DelayedTrades.HostedService;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Euronext.DelayedTrades;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: closing polls keep the resolved session file on disk; SettleKeptSessions settles due owed
/// sessions oldest-first without fabricating capture rows or overwriting any existing marker; authoritative
/// PreviousSession files supersede fallback markers on both shortcut paths even with identical SHA-256;
/// and DelayedTradeScraperWorker keeps DelayedTradesSessionDate monotonic, preserves StaleNotice across
/// intraday passes, does not spend LastRecheckDate on exception, and reports a fallback as an error only when
/// its kept file was partial or failed.
/// </summary>
public class DelayedTradeStaleFallbackTests : IDisposable
{
    private static readonly EquityMarket Lisbon = EquityMarketCatalog.TryGet("euronext-lisbon");
    private static readonly EquityMarket Amsterdam = EquityMarketCatalog.TryGet(
        "euronext-amsterdam"
    );

    private readonly string _cacheRoot = Path.Combine(
        Path.GetTempPath(),
        $"stale-fallback-test-{Guid.NewGuid():N}"
    );

    public void Dispose()
    {
        if (Directory.Exists(_cacheRoot))
            Directory.Delete(_cacheRoot, recursive: true);
    }

    private sealed class SwitchableSource : IDelayedTradeSource
    {
        private readonly EuronextDelayedTradeSource _inner = new(new HttpClient());

        public Func<DelayedTradeWindow, DelayedTradeFile> OnFetch { get; set; }
        public Func<
            DelayedTradeFile,
            DelayedTradeParseCounters,
            IEnumerable<DelayedTradePrint>
        > OnParse { get; set; }
        public int FetchCount { get; private set; }
        public int ParseCount { get; private set; }
        public string SourceKey => EuronextDelayedTradeTerms.SourceKey;
        public DelayedTradeAttribution Attribution => EuronextDelayedTradeTerms.Attribution;

        public Task<DelayedTradeFile> Fetch(
            string locationCode,
            DelayedTradeWindow window,
            CancellationToken cancellationToken
        )
        {
            FetchCount++;
            return Task.FromResult(OnFetch(window));
        }

        public IEnumerable<DelayedTradePrint> Parse(
            DelayedTradeFile served,
            DelayedTradeParseCounters counters
        )
        {
            ParseCount++;
            return OnParse != null ? OnParse(served, counters) : _inner.Parse(served, counters);
        }
    }

    private sealed class RecordingSink : IDelayedTradeSessionSink
    {
        public List<(
            DateOnly Session,
            DelayedTradeSettleOutcome Outcome,
            bool IsWhole
        )> Offers { get; } = [];

        public Task Accept(DelayedTradeSettledSession session, CancellationToken cancellationToken)
        {
            Offers.Add((session.SessionDate, session.Outcome, session.IsWhole));
            return Task.CompletedTask;
        }
    }

    private sealed class WarningLog : ILogger<DelayedTradeScraperWorker>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    private DelayedTradeScraperOptions CreateOptions(int retentionDays = 10) =>
        new() { PartCacheDirectory = _cacheRoot, ClosingSessionRetentionDays = retentionDays };

    private DelayedTradeImportService Service(
        DelayedTradeDbFixture db,
        DelayedTradeScraperOptions options = null
    ) =>
        new(
            db.ScopeFactory,
            new DelayedTradeBarWriter(db.ScopeFactory, NullLogger<DelayedTradeBarWriter>.Instance),
            Options.Create(options ?? CreateOptions()),
            NullLogger<DelayedTradeImportService>.Instance
        );

    private DelayedTradeScraperWorker Worker(
        DelayedTradeDbFixture db,
        DelayedTradeScraperOptions options = null,
        ILogger<DelayedTradeScraperWorker> logger = null
    ) =>
        new(
            db.ScopeFactory,
            Options.Create(options ?? CreateOptions()),
            new ErrorReporter(db.ScopeFactory, NullLogger<ErrorReporter>.Instance),
            logger ?? NullLogger<DelayedTradeScraperWorker>.Instance
        );

    private static DelayedTradeFile LisbonDayFile(
        DateOnly sessionDate,
        DelayedTradeWindow window,
        DateTime fetchedAtUtc,
        decimal closePrice = 4.61m
    )
    {
        var csv =
            "(c) 2025 Euronext N.V. All Rights Reserved.\n"
            + "TradingDateTime,PublicationDateTime,MifidInstrumentID,MifidPrice,MifidQuantity,MifidPriceNotation,MifidCurrency,MmtMarketMechanism,MmtNegotiationIndicator,MmtModificationIndicator,MmtBenchMarkIndicator,MmtContributionToPrice,MmtAlgorithmicIndicator,MmtPublicationMode,Venue,ThirdCountryTradingVenueExecution,TradeUniqueIdentifier,MissingPrice,MmtContingentTransactionIndicator,VenueOfPublication\n"
            + $"\"{sessionDate:yyyy-MM-dd}T10:00:00.000000Z\",\"{sessionDate:yyyy-MM-dd}T10:00:00.100000Z\",\"PTEDP0AM0009\",\"{closePrice.ToString("0.0000000", CultureInfo.InvariantCulture)}\",\"100.0\",\"MONE\",\"EUR\",\"1\",\"-\",\"-\",\"-\",\"-\",\"-\",\"-\",\"XLIS\",\"\",\"T-{sessionDate:yyyyMMdd}-1\",\"\",\"-\",\"XLIS\"\n";
        return TradesFixture.Served(TradesFixture.Zip(csv), window, fetchedAtUtc, "LIS");
    }

    private static DelayedTradeFile NoSessionFile(
        DelayedTradeWindow window,
        DateTime fetchedAtUtc
    ) =>
        new(
            EuronextDelayedTradeTerms.SourceKey,
            "LIS",
            window,
            DelayedTradeFetchOutcome.NoSession,
            EuronextDelayedTradeSource.FileUrl("LIS", window).ToString(),
            EuronextDelayedTradeTerms.TermsUrl,
            null,
            0,
            fetchedAtUtc,
            null
        );

    private static void SeedRegistration(DelayedTradeDbFixture db, string marketCode)
    {
        using var context = db.NewContext();
        context
            .Set<EquityMarketRegistration>()
            .Add(new EquityMarketRegistration { Code = marketCode });
        context.SaveChanges();
    }

    [Fact]
    public async Task PollIntraday_KeepsClosingSnapshotOnlyPastCompletionTime_AndNeverOverwritesWholeWithPartial()
    {
        var db = new DelayedTradeDbFixture();
        db.SeedListing("HYDRA", "NL0009391242", mic: "XAMS", country: "NL");
        db.SeedListing("VBTC", "DE000A28M8D0", mic: "XAMC", country: "NL", currency: "USD");
        db.SeedListing("NAQS", "IE0001ZFMLN7", mic: "XAMS", country: "NL");
        db.SeedListing("NASQ", "IE0001ZFMLN7", mic: "XAMC", country: "NL", currency: "USD");
        var service = Service(db);
        var session = new DateOnly(2026, 12, 8);
        var store = new DelayedTradeSessionFileStore(_cacheRoot);

        // 15:30 UTC (16:30 CET) is before Amsterdam CompletionTime (17:51 CET): do not keep on disk.
        var midSession = new DateTime(2026, 12, 8, 15, 30, 0, DateTimeKind.Utc);
        var mid = await service.PollIntraday(
            Amsterdam,
            new SwitchableSource
            {
                OnFetch = _ =>
                    TradesFixture.Amsterdam(DelayedTradeWindow.CurrentSession, midSession),
            },
            midSession,
            CancellationToken.None
        );
        mid.IsSessionComplete.Should().BeFalse();
        mid.KeptClosingSnapshot.Should().BeFalse();
        store.Read(Amsterdam.Code, session).Should().BeNull();

        // 17:00 UTC (18:00 CET) is past CompletionTime: keep whole snapshot with companions.
        var afterClose = new DateTime(2026, 12, 8, 17, 0, 0, DateTimeKind.Utc);
        var whole = await service.PollIntraday(
            Amsterdam,
            new SwitchableSource
            {
                OnFetch = _ =>
                    TradesFixture.Amsterdam(DelayedTradeWindow.CurrentSession, afterClose),
            },
            afterClose,
            CancellationToken.None
        );
        whole.IsSessionComplete.Should().BeTrue();
        whole.KeptClosingSnapshot.Should().BeTrue();
        whole.IsWhole.Should().BeTrue();
        var kept = store.Read(Amsterdam.Code, session);
        kept.Should().NotBeNull();
        kept.IsWhole.Should().BeTrue();
        kept.File.Companions.Should().ContainSingle();

        // Later partial poll (companion refused) must NEVER overwrite the whole snapshot on disk.
        var laterPartial = await service.PollIntraday(
            Amsterdam,
            new SwitchableSource
            {
                OnFetch = _ =>
                    TradesFixture.WithFunds(
                        TradesFixture.Served(
                            TradesFixture.Zip(
                                TradesFixture.Csv(TradesFixture.AmsterdamEquitiesExcerpt)
                            ),
                            DelayedTradeWindow.CurrentSession,
                            afterClose.AddMinutes(15),
                            "AMS"
                        ),
                        TradesFixture.FundsFailing(
                            new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden)
                        )
                    ),
            },
            afterClose.AddMinutes(15),
            CancellationToken.None
        );
        laterPartial.IsWhole.Should().BeFalse();
        laterPartial.KeptClosingSnapshot.Should().BeFalse();
        var stillWhole = store.Read(Amsterdam.Code, session);
        stillWhole.Should().NotBeNull();
        stillWhole.IsWhole.Should().BeTrue();
        stillWhole.File.Companions.Single().Outcome.Should().Be(DelayedTradeFetchOutcome.Served);
    }

    [Fact]
    public async Task SettleKeptSessions_WalksOldestFirst_SkipsMarked_SkipsCaptureRows_AndValidatesDateAndSha()
    {
        var db = new DelayedTradeDbFixture();
        var edp = db.SeedListing("EDP", "PTEDP0AM0009");
        var service = Service(db);
        var store = new DelayedTradeSessionFileStore(_cacheRoot);

        var day1 = new DateOnly(2026, 12, 24);
        var day2 = new DateOnly(2026, 12, 28);
        var day3 = new DateOnly(2026, 12, 29);
        var day4 = new DateOnly(2026, 12, 30);

        store.Keep(
            Lisbon.Code,
            day1,
            LisbonDayFile(
                day1,
                DelayedTradeWindow.CurrentSession,
                new DateTime(2026, 12, 24, 17, 0, 0, DateTimeKind.Utc),
                4.10m
            ),
            isWhole: true,
            unreadCount: 0
        );
        store.Keep(
            Lisbon.Code,
            day2,
            LisbonDayFile(
                day2,
                DelayedTradeWindow.CurrentSession,
                new DateTime(2026, 12, 28, 17, 0, 0, DateTimeKind.Utc),
                4.20m
            ),
            isWhole: true,
            unreadCount: 0
        );
        // day3: stored under day3, but file contents actually belong to day1 (mismatched date -> must refuse before writing bars!).
        store.Keep(
            Lisbon.Code,
            day3,
            LisbonDayFile(
                day1,
                DelayedTradeWindow.CurrentSession,
                new DateTime(2026, 12, 29, 17, 0, 0, DateTimeKind.Utc),
                4.30m
            ),
            isWhole: true,
            unreadCount: 0
        );
        // day4: pre-existing marker -> must NEVER be parsed or overwritten.
        using (var context = db.NewContext())
        {
            context
                .Set<DelayedTradeImportPartition>()
                .Add(
                    new DelayedTradeImportPartition
                    {
                        Dataset = DelayedTradeDataset.SettledBars,
                        PartitionDate = day4,
                        ScopeKey = Lisbon.Code,
                        SourceUrl = EuronextDelayedTradeSource
                            .FileUrl("LIS", DelayedTradeWindow.PreviousSession)
                            .ToString(),
                        TermsUrl = EuronextDelayedTradeTerms.TermsUrl,
                        FileSha256 = new string('a', 64),
                    }
                );
            context.SaveChanges();
        }
        store.Keep(
            Lisbon.Code,
            day4,
            LisbonDayFile(
                day4,
                DelayedTradeWindow.CurrentSession,
                new DateTime(2026, 12, 30, 17, 0, 0, DateTimeKind.Utc),
                4.40m
            ),
            isWhole: true,
            unreadCount: 0
        );

        var source = new SwitchableSource();
        var utcNow = new DateTime(2026, 12, 31, 9, 0, 0, DateTimeKind.Utc);
        // Pass in unsorted order; SettleKeptSessions must walk oldest-first.
        var results = await service.SettleKeptSessions(
            Lisbon,
            source,
            [day4, day2, day3, day1],
            utcNow,
            CancellationToken.None
        );

        results.Select(entry => entry.SessionDate).Should().Equal(day1, day2, day3, day4);
        results[0].Result.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        results[1].Result.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        results[2].Result.Outcome.Should().Be(DelayedTradeSettleOutcome.Refused);
        results[3].Result.Outcome.Should().Be(DelayedTradeSettleOutcome.AlreadyImported);
        source.FetchCount.Should().Be(0, "disk replay makes zero venue requests");

        var prices = db.Prices(db.ListingOf(edp).Id);
        prices.Select(bar => (bar.Date, bar.Close)).Should().Equal((day1, 4.10m), (day2, 4.20m));

        using (var context = db.NewContext())
        {
            context
                .Set<DelayedTradeFileCapture>()
                .Should()
                .BeEmpty("recordCapture: false never fabricates capture rows on disk replay");
            var marker4 = context
                .Set<DelayedTradeImportPartition>()
                .Single(row => row.PartitionDate == day4);
            marker4.FileSha256.Should().Be(new string('a', 64), "existing marker was untouched");
        }
    }

    [Fact]
    public async Task AuthoritativePreviousSession_RederivesFallbackMarkerOnBothShortcuts_EvenWithIdenticalSha256()
    {
        var sink = new RecordingSink();
        var db = new DelayedTradeDbFixture(services =>
            services.AddSingleton<IDelayedTradeSessionSink>(sink)
        );
        db.SeedListing("EDP", "PTEDP0AM0009");
        var service = Service(db);
        var store = new DelayedTradeSessionFileStore(_cacheRoot);

        var day1 = new DateOnly(2026, 9, 14);
        var day2 = new DateOnly(2026, 9, 15);
        var day1Closing = LisbonDayFile(
            day1,
            DelayedTradeWindow.CurrentSession,
            new DateTime(2026, 9, 14, 17, 0, 0, DateTimeKind.Utc),
            4.50m
        );
        var day2Closing = LisbonDayFile(
            day2,
            DelayedTradeWindow.CurrentSession,
            new DateTime(2026, 9, 15, 17, 0, 0, DateTimeKind.Utc),
            4.60m
        );
        store.Keep(Lisbon.Code, day1, day1Closing, isWhole: true, unreadCount: 0);
        store.Keep(Lisbon.Code, day2, day2Closing, isWhole: true, unreadCount: 0);

        var source = new SwitchableSource();
        var settleTime = new DateTime(2026, 9, 16, 10, 0, 0, DateTimeKind.Utc);

        // Settle day1 & day2 via fallback (markers have CURRENT_TRADING_DAY URL).
        await service.SettleKeptSessions(
            Lisbon,
            source,
            [day1, day2],
            settleTime,
            CancellationToken.None
        );

        // Shortcut 1 (latest-hash shortcut): PREVIOUS_TRADING_DAY arrives for day2 (latest marker) with IDENTICAL bytes & SHA-256!
        var day2Authoritative = day2Closing with
        {
            Window = DelayedTradeWindow.PreviousSession,
            SourceUrl = EuronextDelayedTradeSource
                .FileUrl("LIS", DelayedTradeWindow.PreviousSession)
                .ToString(),
            FetchedAtUtc = settleTime.AddHours(1),
        };
        day2Authoritative.SessionSha256.Should().Be(day2Closing.SessionSha256);
        source.OnFetch = _ => day2Authoritative;

        var upgradeLatest = await service.SettleSession(
            Lisbon,
            source,
            rederive: false,
            settleTime.AddHours(1),
            CancellationToken.None
        );

        upgradeLatest.Outcome.Should().Be(DelayedTradeSettleOutcome.Rederived);
        upgradeLatest.Partition.SourceUrl.Should().Be(day2Authoritative.SourceUrl);
        upgradeLatest.Partition.RederivedCount.Should().Be(1);

        // Shortcut 2 (per-date marker shortcut): PREVIOUS_TRADING_DAY arrives for older day1 (NOT latest marker) with IDENTICAL SHA-256!
        var day1Authoritative = day1Closing with
        {
            Window = DelayedTradeWindow.PreviousSession,
            SourceUrl = EuronextDelayedTradeSource
                .FileUrl("LIS", DelayedTradeWindow.PreviousSession)
                .ToString(),
            FetchedAtUtc = settleTime.AddHours(2),
        };
        day1Authoritative.SessionSha256.Should().Be(day1Closing.SessionSha256);
        source.OnFetch = _ => day1Authoritative;

        var upgradeOlder = await service.SettleSession(
            Lisbon,
            source,
            rederive: false,
            settleTime.AddHours(2),
            CancellationToken.None
        );

        upgradeOlder.Outcome.Should().Be(DelayedTradeSettleOutcome.Rederived);
        upgradeOlder.Partition.SourceUrl.Should().Be(day1Authoritative.SourceUrl);
        upgradeOlder.Partition.RederivedCount.Should().Be(1);

        sink.Offers.Where(offer => offer.Outcome == DelayedTradeSettleOutcome.Rederived)
            .Select(offer => offer.Session)
            .Should()
            .Equal(day2, day1);

        // Reverse direction: a CurrentSession fallback NEVER overwrites an existing PreviousSession marker.
        var fallbackAgain = await service.SettleKeptSessions(
            Lisbon,
            source,
            [day1, day2],
            settleTime.AddHours(3),
            CancellationToken.None
        );
        fallbackAgain
            .Should()
            .OnlyContain(entry =>
                entry.Result.Outcome == DelayedTradeSettleOutcome.AlreadyImported
            );
    }

    [Fact]
    public async Task SettleKeptSessions_PartialKeptSessionPreservesUnreadCount_AndKeptFeedBarCountsAsLanded()
    {
        var db = new DelayedTradeDbFixture();
        var share = db.SeedListing("HYDRA", "NL0009391242", mic: "XAMS", country: "NL");
        db.SeedListing("VBTC", "DE000A28M8D0", mic: "XAMC", country: "NL", currency: "USD");
        // Seed a feed bar on the same basis (#5546): KeptFeedBar must still count as landed!
        var session = new DateOnly(2026, 12, 8);
        db.SeedPrice(
            db.ListingOf(share),
            session,
            close: 191.5m,
            sourceTicker: "HYDRA",
            volume: 90
        );

        var partialFile = TradesFixture.WithFunds(
            TradesFixture.Served(
                TradesFixture.Zip(TradesFixture.Csv(TradesFixture.AmsterdamEquitiesExcerpt)),
                DelayedTradeWindow.CurrentSession,
                new DateTime(2026, 12, 8, 17, 0, 0, DateTimeKind.Utc),
                "AMS"
            ),
            TradesFixture.FundsFailing(
                new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden)
            )
        );
        var store = new DelayedTradeSessionFileStore(_cacheRoot);
        store.Keep(Amsterdam.Code, session, partialFile, isWhole: false, unreadCount: 1);

        var results = await Service(db)
            .SettleKeptSessions(
                Amsterdam,
                new SwitchableSource(),
                [session],
                new DateTime(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc),
                CancellationToken.None
            );

        var entry = results.Should().ContainSingle().Subject;
        entry.Result.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        entry.Result.IsWhole.Should().BeFalse();
        entry.Result.Partition.UnreadFileCount.Should().Be(1);
        db.Prices(db.ListingOf(share).Id).Single().SourceTicker.Should().Be("HYDRA");
    }

    [Fact]
    public async Task Worker_StaleFallback_KeepsSessionDateMonotonic_PreservesStaleNoticeAcrossIntraday_AndClearsOnAuthoritative()
    {
        var source = new SwitchableSource();
        var options = CreateOptions();
        var db = new DelayedTradeDbFixture(services =>
        {
            services.AddSingleton<IDelayedTradeSource>(source);
            services.AddSingleton<DelayedTradeBarWriter>();
            services.AddSingleton(Options.Create(options));
            services.AddScoped<DelayedTradeImportService>();
        });
        db.SeedListing("EDP", "PTEDP0AM0009");
        SeedRegistration(db, Lisbon.Code);

        var worker = Worker(db, options);
        var state = new DelayedTradeMarketState();

        var day1 = new DateOnly(2026, 9, 14); // Monday
        var day2 = new DateOnly(2026, 9, 15); // Tuesday
        var day1Prev = LisbonDayFile(
            day1,
            DelayedTradeWindow.PreviousSession,
            new DateTime(2026, 9, 15, 5, 0, 0, DateTimeKind.Utc),
            4.50m
        );
        var day2Current = LisbonDayFile(
            day2,
            DelayedTradeWindow.CurrentSession,
            new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc),
            4.61m
        );

        // 1. Settle Monday authoritatively on Tuesday morning.
        source.OnFetch = _ => day1Prev;
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: false, Settle: true, Recheck: false, Rederive: false),
            state,
            new DateTime(2026, 9, 15, 5, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        // 2. Tuesday closing poll keeps Tuesday's CURRENT_TRADING_DAY file on disk.
        source.OnFetch = _ => day2Current;
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: true, Settle: false, Recheck: false, Rederive: false),
            state,
            new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc),
            CancellationToken.None
        );
        state.ClosingPollResolvedDate.Should().Be(day2);

        // 3. Wednesday 08:00 Lisbon (07:00 UTC): PREVIOUS_TRADING_DAY is frozen on Monday (day1)!
        //    Fallback settles Tuesday (day2) from kept closing file, advances SettledThroughDate, sets StaleNotice, and raises no error.
        source.OnFetch = _ =>
            day1Prev with
            {
                FetchedAtUtc = new DateTime(2026, 9, 16, 7, 0, 0, DateTimeKind.Utc),
            };
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: false, Settle: true, Recheck: false, Rederive: false),
            state,
            new DateTime(2026, 9, 16, 7, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );
        state.SettledThroughDate.Should().Be(day2, "whole fallback advances SettledThroughDate");
        state.NewestMarkerFallbackDate.Should().Be(day2);
        state.StaleNotice.Should().NotBeNullOrEmpty();

        using (var context = db.NewContext())
        {
            var reg = context.Set<EquityMarketRegistration>().Single(r => r.Code == Lisbon.Code);
            reg.DelayedTradesSessionDate.Should().Be(day2);
            reg.DelayedTradesLastError.Should().Contain("2026-09-15");
            context.Set<Error>().Should().BeEmpty("the whole kept file settled the session");
        }

        // 4. Wednesday midday recheck STILL sees frozen Monday (day1): DelayedTradesSessionDate must stay day2 (monotonic!),
        //    and the repeated stale check raises no error either.
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: false, Settle: false, Recheck: true, Rederive: true),
            state,
            new DateTime(2026, 9, 16, 10, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );
        using (var context = db.NewContext())
        {
            var reg = context.Set<EquityMarketRegistration>().Single(r => r.Code == Lisbon.Code);
            reg.DelayedTradesSessionDate.Should().Be(day2, "never regresses to stale day1");
            reg.DelayedTradesLastError.Should().Contain("2026-09-15");
            context.Set<Error>().Should().BeEmpty();
        }

        // 5. Intraday-only pass on Wednesday must NOT wipe DelayedTradesLastError while StaleNotice is active.
        var day3 = new DateOnly(2026, 9, 16);
        source.OnFetch = _ =>
            LisbonDayFile(
                day3,
                DelayedTradeWindow.CurrentSession,
                new DateTime(2026, 9, 16, 11, 0, 0, DateTimeKind.Utc),
                4.70m
            );
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: true, Settle: false, Recheck: false, Rederive: false),
            state,
            new DateTime(2026, 9, 16, 11, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );
        using (var context = db.NewContext())
        {
            var reg = context.Set<EquityMarketRegistration>().Single(r => r.Code == Lisbon.Code);
            reg.DelayedTradesLastError.Should()
                .Contain("2026-09-15", "intraday pass preserves StaleNotice");
        }

        // 6. Late authoritative check after Wednesday closing poll: Euronext finally flipped PREVIOUS_TRADING_DAY to day2 (identical bytes)!
        //    Authoritative re-derivation runs, clears NewestMarkerFallbackDate and StaleNotice, and clears DelayedTradesLastError.
        var day2Auth = day2Current with
        {
            Window = DelayedTradeWindow.PreviousSession,
            SourceUrl = EuronextDelayedTradeSource
                .FileUrl("LIS", DelayedTradeWindow.PreviousSession)
                .ToString(),
            FetchedAtUtc = new DateTime(2026, 9, 16, 16, 10, 0, DateTimeKind.Utc),
        };
        source.OnFetch = _ => day2Auth;
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(
                Intraday: false,
                Settle: true,
                Recheck: false,
                Rederive: false,
                LateAuthoritativeCheck: true
            ),
            state,
            new DateTime(2026, 9, 16, 16, 10, 0, DateTimeKind.Utc),
            CancellationToken.None
        );
        state.NewestMarkerFallbackDate.Should().BeNull();
        state.StaleNotice.Should().BeNull();
        state.LastLateAuthoritativeCheckDate.Should().Be(day3);
        using (var context = db.NewContext())
        {
            var reg = context.Set<EquityMarketRegistration>().Single(r => r.Code == Lisbon.Code);
            reg.DelayedTradesLastError.Should()
                .BeNull("cleared once authoritative coverage catches up");
            var marker = context
                .Set<DelayedTradeImportPartition>()
                .Single(m => m.PartitionDate == day2);
            marker.SourceUrl.Should().Be(day2Auth.SourceUrl);
            marker.RederivedCount.Should().Be(1);
        }
    }

    // What Lisbon served on New Year's Day 2027: the previous-session file still held 30 December, and the whole closing
    // file kept on the 31st settled that session.
    [Fact]
    public async Task Worker_WholeKeptClosingFile_IsLoggedWithoutAnError_AndTheMarketStaysStale()
    {
        var source = new SwitchableSource();
        var options = CreateOptions();
        var db = new DelayedTradeDbFixture(services =>
        {
            services.AddSingleton<IDelayedTradeSource>(source);
            services.AddSingleton<DelayedTradeBarWriter>();
            services.AddSingleton(Options.Create(options));
            services.AddScoped<DelayedTradeImportService>();
        });
        var edp = db.SeedListing("EDP", "PTEDP0AM0009");
        SeedRegistration(db, Lisbon.Code);
        var served = new DateOnly(2026, 12, 30);
        var settled = new DateOnly(2026, 12, 31);
        var morningAfterServed = new DateTime(2026, 12, 31, 5, 0, 0, DateTimeKind.Utc);
        var afterClose = new DateTime(2026, 12, 31, 17, 30, 0, DateTimeKind.Utc);
        var newYear = new DateTime(2027, 1, 1, 9, 0, 0, DateTimeKind.Utc);
        var settle = new DelayedTradePlan(
            Intraday: false,
            Settle: true,
            Recheck: false,
            Rederive: false
        );
        var log = new WarningLog();
        var worker = Worker(db, options, log);
        var state = new DelayedTradeMarketState();

        source.OnFetch = window => LisbonDayFile(served, window, morningAfterServed, 4.50m);
        await worker.RunMarket(Lisbon, settle, state, morningAfterServed, CancellationToken.None);
        source.OnFetch = window => LisbonDayFile(settled, window, afterClose, 4.61m);
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: true, Settle: false, Recheck: false, Rederive: false),
            state,
            afterClose,
            CancellationToken.None
        );
        log.Warnings.Should().BeEmpty();
        source.OnFetch = window => LisbonDayFile(served, window, newYear, 4.50m);
        await worker.RunMarket(Lisbon, settle, state, newYear, CancellationToken.None);

        var warning = log.Warnings.Should().ContainSingle().Subject;
        warning.Should().StartWith("euronext-lisbon previous-session file is stale");
        warning.Should().EndWith("settled 12/31/2026 from kept closing file (whole)");
        db.Prices(db.ListingOf(edp).Id)
            .Select(bar => (bar.Date, bar.Close))
            .Should()
            .Equal((served, 4.50m), (settled, 4.61m));
        state.SettledThroughDate.Should().Be(settled);
        state.NewestMarkerFallbackDate.Should().Be(settled);
        using var context = db.NewContext();
        context.Set<Error>().Should().BeEmpty("the session settled whole, so nothing is missing");
        var registration = context.Set<EquityMarketRegistration>().Single();
        registration.DelayedTradesSessionDate.Should().Be(settled);
        registration
            .DelayedTradesLastError.Should()
            .Be(
                "stale previous-session file (served 2026-12-30); 2026-12-31 settled from closing file awaiting authoritative file"
            );
    }

    [Fact]
    public async Task Worker_PartialKeptClosingFile_StillReportsAnError()
    {
        var source = new SwitchableSource();
        var options = CreateOptions();
        var db = new DelayedTradeDbFixture(services =>
        {
            services.AddSingleton<IDelayedTradeSource>(source);
            services.AddSingleton<DelayedTradeBarWriter>();
            services.AddSingleton(Options.Create(options));
            services.AddScoped<DelayedTradeImportService>();
        });
        db.SeedListing("HYDRA", "NL0009391242", mic: "XAMS", country: "NL");
        db.SeedListing("VBTC", "DE000A28M8D0", mic: "XAMC", country: "NL", currency: "USD");
        SeedRegistration(db, Amsterdam.Code);
        var session = new DateOnly(2026, 12, 8);
        new DelayedTradeSessionFileStore(_cacheRoot).Keep(
            Amsterdam.Code,
            session,
            TradesFixture.WithFunds(
                TradesFixture.Served(
                    TradesFixture.Zip(TradesFixture.Csv(TradesFixture.AmsterdamEquitiesExcerpt)),
                    DelayedTradeWindow.CurrentSession,
                    new DateTime(2026, 12, 8, 17, 0, 0, DateTimeKind.Utc),
                    "AMS"
                ),
                TradesFixture.FundsFailing(
                    new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden)
                )
            ),
            isWhole: false,
            unreadCount: 1
        );
        var nextMorning = new DateTime(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc);
        source.OnFetch = window => NoSessionFile(window, nextMorning);

        await Worker(db, options)
            .RunMarket(
                Amsterdam,
                new DelayedTradePlan(
                    Intraday: false,
                    Settle: true,
                    Recheck: false,
                    Rederive: false
                ),
                new DelayedTradeMarketState(),
                nextMorning,
                CancellationToken.None
            );

        using var context = db.NewContext();
        context
            .Set<Error>()
            .Should()
            .ContainSingle(error =>
                error.Context == $"DelayedTradesFallback({Amsterdam.Code})"
                && error.Message.Contains(
                    "settled 2026-12-08 from kept closing file (partial (1 unread companion file(s)))"
                )
            );
    }

    [Fact]
    public async Task Worker_SettleException_DoesNotSpendLastRecheckDate_AndStillRunsFallback()
    {
        var source = new SwitchableSource();
        var options = CreateOptions();
        var db = new DelayedTradeDbFixture(services =>
        {
            services.AddSingleton<IDelayedTradeSource>(source);
            services.AddSingleton<DelayedTradeBarWriter>();
            services.AddSingleton(Options.Create(options));
            services.AddScoped<DelayedTradeImportService>();
        });
        db.SeedListing("EDP", "PTEDP0AM0009");
        SeedRegistration(db, Lisbon.Code);

        var worker = Worker(db, options);
        var state = new DelayedTradeMarketState();
        var day1 = new DateOnly(2026, 9, 15);
        var day1Current = LisbonDayFile(
            day1,
            DelayedTradeWindow.CurrentSession,
            new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc),
            4.61m
        );

        // Keep day1 closing snapshot via intraday poll.
        source.OnFetch = _ => day1Current;
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: true, Settle: false, Recheck: false, Rederive: false),
            state,
            new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        // Next day recheck: SettleSession throws, so LastRecheckDate must NOT be spent,
        // AND fallback MUST still settle day1 from disk!
        source.OnFetch = _ => throw new HttpRequestException("503 Service Unavailable");
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: false, Settle: true, Recheck: true, Rederive: true),
            state,
            new DateTime(2026, 9, 16, 10, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        state.LastRecheckDate.Should().BeNull("exception must not spend LastRecheckDate");
        state.SettledThroughDate.Should().Be(day1);
        using var context = db.NewContext();
        context
            .Set<DelayedTradeImportPartition>()
            .Single(m => m.PartitionDate == day1)
            .SourceUrl.Should()
            .Be(day1Current.SourceUrl);
    }

    [Fact]
    public async Task Worker_LostAndExpiredOwedSessions_AlertOncePerProcess_AndHolidayClosingPollResolvesToday()
    {
        var source = new SwitchableSource();
        var options = CreateOptions(retentionDays: 10);
        var db = new DelayedTradeDbFixture(services =>
        {
            services.AddSingleton<IDelayedTradeSource>(source);
            services.AddSingleton<DelayedTradeBarWriter>();
            services.AddSingleton(Options.Create(options));
            services.AddScoped<DelayedTradeImportService>();
        });
        db.SeedListing("EDP", "PTEDP0AM0009");
        SeedRegistration(db, Lisbon.Code);

        var worker = Worker(db, options);
        var state = new DelayedTradeMarketState();
        var lostDay = new DateOnly(2026, 9, 14);
        var expiredDay = new DateOnly(2026, 9, 1);

        // Seed an intraday capture for lostDay (NO closing file on disk) and an expired closing folder on disk (unsettled).
        using (var context = db.NewContext())
        {
            context
                .Set<DelayedTradeFileCapture>()
                .Add(
                    new DelayedTradeFileCapture
                    {
                        SourceKey = EuronextDelayedTradeTerms.SourceKey,
                        LocationCode = "LIS",
                        MarketCode = Lisbon.Code,
                        Window = DelayedTradeWindow.CurrentSession,
                        Outcome = DelayedTradeFetchOutcome.Served,
                        SourceUrl = EuronextDelayedTradeSource
                            .FileUrl("LIS", DelayedTradeWindow.CurrentSession)
                            .ToString(),
                        TermsUrl = EuronextDelayedTradeTerms.TermsUrl,
                        Sha256 = new string('b', 64),
                        Bytes = 100,
                        Rows = 1,
                        SessionDate = lostDay,
                        FetchedAtUtc = new DateTime(2026, 9, 14, 12, 0, 0, DateTimeKind.Utc),
                    }
                );
            context.SaveChanges();
        }
        new DelayedTradeSessionFileStore(_cacheRoot).Keep(
            Lisbon.Code,
            expiredDay,
            LisbonDayFile(
                expiredDay,
                DelayedTradeWindow.CurrentSession,
                new DateTime(2026, 9, 1, 16, 10, 0, DateTimeKind.Utc)
            ),
            isWhole: true,
            unreadCount: 0
        );

        // Seed state from DB + store.
        await worker.SeedMarketState(
            Lisbon,
            state,
            new DateTime(2026, 9, 15, 8, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );
        state.OwedSessions.Should().Contain(lostDay);

        // Two consecutive settle passes where PREVIOUS_TRADING_DAY returns NoSession:
        // lostDay alerts ONCE and expiredDay alerts ONCE (never duplicated on pass 2!).
        source.OnFetch = window =>
            NoSessionFile(window, new DateTime(2026, 9, 15, 8, 0, 0, DateTimeKind.Utc));
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: false, Settle: true, Recheck: false, Rederive: false),
            state,
            new DateTime(2026, 9, 15, 8, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: false, Settle: true, Recheck: false, Rederive: false),
            state,
            new DateTime(2026, 9, 15, 9, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        using (var context = db.NewContext())
        {
            var staleErrors = context
                .Set<Error>()
                .Where(e => e.Context == $"DelayedTradesStale({Lisbon.Code})")
                .ToList();
            staleErrors
                .Should()
                .HaveCount(2, "one for expiredDay and one for lostDay, never repeated");
            staleErrors.Should().Contain(e => e.Message.Contains("2026-09-01"));
            staleErrors.Should().Contain(e => e.Message.Contains("2026-09-14"));
        }

        // Holiday closing poll on 2026-09-15 past CompletionTime where CURRENT_TRADING_DAY still serves 2026-09-14:
        // files the snapshot under 2026-09-14 AND resolves 2026-09-15's closing poll so no 15m loop until midnight.
        source.OnFetch = _ =>
            LisbonDayFile(
                lostDay,
                DelayedTradeWindow.CurrentSession,
                new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc)
            );
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: true, Settle: false, Recheck: false, Rederive: false),
            state,
            new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc),
            CancellationToken.None
        );
        state.ClosingPollResolvedDate.Should().Be(new DateOnly(2026, 9, 15));
        new DelayedTradeSessionFileStore(_cacheRoot)
            .Read(Lisbon.Code, lostDay)
            .Should()
            .NotBeNull();
    }

    [Fact]
    public async Task ConcurrentAuthoritativeAndFallbackSettle_NeverLetsFallbackOverwriteAuthoritativeBars()
    {
        var db = new DelayedTradeDbFixture();
        var edp = db.SeedListing("EDP", "PTEDP0AM0009");
        var session = new DateOnly(2026, 9, 15);
        var fallbackFile = LisbonDayFile(
            session,
            DelayedTradeWindow.CurrentSession,
            new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc),
            4.10m
        );
        var authoritativeFile = LisbonDayFile(
            session,
            DelayedTradeWindow.PreviousSession,
            new DateTime(2026, 9, 16, 7, 0, 0, DateTimeKind.Utc),
            4.99m
        );
        new DelayedTradeSessionFileStore(_cacheRoot).Keep(
            Lisbon.Code,
            session,
            fallbackFile,
            isWhole: true,
            unreadCount: 0
        );

        var inner = new EuronextDelayedTradeSource(new HttpClient());
        var parsedBoth = new Barrier(2);
        var authParses = 0;
        var fallbackParses = 0;
        var authSource = new SwitchableSource
        {
            OnFetch = _ => authoritativeFile,
            OnParse = (file, counters) =>
            {
                var prints = inner.Parse(file, counters).ToList();
                if (Interlocked.Increment(ref authParses) == 2)
                    parsedBoth.SignalAndWait(TimeSpan.FromSeconds(5));
                return prints;
            },
        };
        var fallbackSource = new SwitchableSource
        {
            OnParse = (file, counters) =>
            {
                var prints = inner.Parse(file, counters).ToList();
                if (Interlocked.Increment(ref fallbackParses) == 2)
                    parsedBoth.SignalAndWait(TimeSpan.FromSeconds(5));
                return prints;
            },
        };

        var settleAt = new DateTime(2026, 9, 16, 9, 0, 0, DateTimeKind.Utc);
        var authTask = Task.Run(() =>
            Service(db).SettleSession(Lisbon, authSource, false, settleAt, CancellationToken.None)
        );
        var fallbackTask = Task.Run(() =>
            Service(db)
                .SettleKeptSessions(
                    Lisbon,
                    fallbackSource,
                    [session],
                    settleAt,
                    CancellationToken.None
                )
        );
        await Task.WhenAll(authTask, fallbackTask);

        // Whichever entered the lock first, the final bar MUST hold the authoritative 4.99m price and marker URL.
        db.Prices(db.ListingOf(edp).Id).Single().Close.Should().Be(4.99m);
        using var context = db.NewContext();
        context
            .Set<DelayedTradeImportPartition>()
            .Single(m => m.PartitionDate == session)
            .SourceUrl.Should()
            .Be(authoritativeFile.SourceUrl);
    }

    [Fact]
    public async Task Worker_RetryKeptFallbackPlan_SettlesFromDiskWithZeroVenueRequests()
    {
        var source = new SwitchableSource();
        var options = CreateOptions();
        var db = new DelayedTradeDbFixture(services =>
        {
            services.AddSingleton<IDelayedTradeSource>(source);
            services.AddSingleton<DelayedTradeBarWriter>();
            services.AddSingleton(Options.Create(options));
            services.AddScoped<DelayedTradeImportService>();
        });
        var edp = db.SeedListing("EDP", "PTEDP0AM0009");
        SeedRegistration(db, Lisbon.Code);

        var day1 = new DateOnly(2026, 9, 14);
        var day1Closing = LisbonDayFile(
            day1,
            DelayedTradeWindow.CurrentSession,
            new DateTime(2026, 9, 14, 16, 10, 0, DateTimeKind.Utc),
            4.55m
        );
        new DelayedTradeSessionFileStore(_cacheRoot).Keep(
            Lisbon.Code,
            day1,
            day1Closing,
            isWhole: true,
            unreadCount: 0
        );
        using (var context = db.NewContext())
        {
            context
                .Set<DelayedTradeFileCapture>()
                .Add(
                    new DelayedTradeFileCapture
                    {
                        SourceKey = EuronextDelayedTradeTerms.SourceKey,
                        LocationCode = "LIS",
                        MarketCode = Lisbon.Code,
                        Window = DelayedTradeWindow.CurrentSession,
                        Outcome = DelayedTradeFetchOutcome.Served,
                        SourceUrl = day1Closing.SourceUrl,
                        TermsUrl = EuronextDelayedTradeTerms.TermsUrl,
                        Sha256 = day1Closing.Sha256,
                        Bytes = day1Closing.Bytes,
                        Rows = 1,
                        SessionDate = day1,
                        FetchedAtUtc = day1Closing.FetchedAtUtc,
                    }
                );
            context.SaveChanges();
        }

        var worker = Worker(db, options);
        var state = new DelayedTradeMarketState
        {
            SettledThroughDate = new DateOnly(2026, 9, 15),
            LastRecheckDate = new DateOnly(2026, 9, 16),
            ClosingPollResolvedDate = new DateOnly(2026, 9, 16),
        };
        state.OwedSessions.Add(day1);
        state.KeptOwedSessions.Add(day1);
        source.OnFetch = _ => throw new InvalidOperationException("must not call venue");

        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(
                Intraday: false,
                Settle: false,
                Recheck: false,
                Rederive: false,
                RetryKeptFallback: true
            ),
            state,
            new DateTime(2026, 9, 16, 9, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        source.FetchCount.Should().Be(0, "RetryKeptFallback reads only from disk");
        db.Prices(db.ListingOf(edp).Id).Single().Close.Should().Be(4.55m);
        state.OwedSessions.Should().NotContain(day1);
    }

    [Fact]
    public async Task Worker_SettleKeptSessions_OneThrowingDayIsTheOnlyErrorAndStaysRetryableWhileOthersSettle()
    {
        var inner = new EuronextDelayedTradeSource(new HttpClient());
        var day1 = new DateOnly(2026, 9, 14);
        var day2 = new DateOnly(2026, 9, 15);
        var day3 = new DateOnly(2026, 9, 16);
        var day1File = LisbonDayFile(
            day1,
            DelayedTradeWindow.CurrentSession,
            new DateTime(2026, 9, 14, 16, 10, 0, DateTimeKind.Utc),
            4.10m
        );
        var day2File = LisbonDayFile(
            day2,
            DelayedTradeWindow.CurrentSession,
            new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc),
            4.20m
        );
        var day3File = LisbonDayFile(
            day3,
            DelayedTradeWindow.CurrentSession,
            new DateTime(2026, 9, 16, 16, 10, 0, DateTimeKind.Utc),
            4.30m
        );

        var source = new SwitchableSource
        {
            OnFetch = window =>
                NoSessionFile(window, new DateTime(2026, 9, 17, 9, 0, 0, DateTimeKind.Utc)),
            OnParse = (file, counters) =>
                file.Sha256 == day2File.Sha256
                    ? throw new InvalidOperationException("simulated day2 parse failure")
                    : inner.Parse(file, counters),
        };

        var options = CreateOptions();
        var db = new DelayedTradeDbFixture(services =>
        {
            services.AddSingleton<IDelayedTradeSource>(source);
            services.AddSingleton<DelayedTradeBarWriter>();
            services.AddSingleton(Options.Create(options));
            services.AddScoped<DelayedTradeImportService>();
        });
        var edp = db.SeedListing("EDP", "PTEDP0AM0009");
        SeedRegistration(db, Lisbon.Code);

        var store = new DelayedTradeSessionFileStore(_cacheRoot);
        foreach (var (day, file) in new[] { (day1, day1File), (day2, day2File), (day3, day3File) })
        {
            store.Keep(Lisbon.Code, day, file, isWhole: true, unreadCount: 0);
            using var seed = db.NewContext();
            seed.Set<DelayedTradeFileCapture>()
                .Add(
                    new DelayedTradeFileCapture
                    {
                        SourceKey = EuronextDelayedTradeTerms.SourceKey,
                        LocationCode = "LIS",
                        MarketCode = Lisbon.Code,
                        Window = DelayedTradeWindow.CurrentSession,
                        Outcome = DelayedTradeFetchOutcome.Served,
                        SourceUrl = file.SourceUrl,
                        TermsUrl = EuronextDelayedTradeTerms.TermsUrl,
                        Sha256 = file.Sha256,
                        Bytes = file.Bytes,
                        Rows = 1,
                        SessionDate = day,
                        FetchedAtUtc = file.FetchedAtUtc,
                    }
                );
            seed.SaveChanges();
        }

        var worker = Worker(db, options);
        var state = new DelayedTradeMarketState();
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: false, Settle: true, Recheck: false, Rederive: false),
            state,
            new DateTime(2026, 9, 17, 9, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        // Day 1 and day 3 both settled whole; day 2 alone reported its exception and stayed retryable!
        db.Prices(db.ListingOf(edp).Id)
            .Select(bar => (bar.Date, bar.Close))
            .Should()
            .Equal((day1, 4.10m), (day3, 4.30m));
        state.OwedSessions.Should().Contain(day2).And.NotContain(day1).And.NotContain(day3);
        state.KeptOwedSessions.Should().Contain(day2);

        using var context = db.NewContext();
        context
            .Set<Error>()
            .Should()
            .ContainSingle()
            .Which.Context.Should()
            .Be($"SettleKeptSessions({Lisbon.Code}) 2026-09-15");
    }

    [Fact]
    public async Task Worker_NothingMatchedWithNullSessionDate_DoesNotResolveClosingPoll()
    {
        var source = new SwitchableSource();
        var options = CreateOptions();
        var db = new DelayedTradeDbFixture(services =>
        {
            services.AddSingleton<IDelayedTradeSource>(source);
            services.AddSingleton<DelayedTradeBarWriter>();
            services.AddSingleton(Options.Create(options));
            services.AddScoped<DelayedTradeImportService>();
        });
        // Seed NO listings so the served file matches nothing -> Outcome = NothingMatched, SessionDate = null.
        SeedRegistration(db, Lisbon.Code);

        var day = new DateOnly(2026, 9, 15);
        var afterClose = new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc);
        source.OnFetch = _ => LisbonDayFile(day, DelayedTradeWindow.CurrentSession, afterClose);

        var worker = Worker(db, options);
        var state = new DelayedTradeMarketState();
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(Intraday: true, Settle: false, Recheck: false, Rederive: false),
            state,
            afterClose,
            CancellationToken.None
        );

        state
            .ClosingPollResolvedDate.Should()
            .BeNull("NothingMatched with null date must keep closing retries alive");
    }
}
