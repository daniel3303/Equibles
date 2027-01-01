using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data.Models;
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
using Equibles.Prices.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// The venue's previous-session file stayed on 2026-12-23 until early 2026-12-30, then rolled straight to the 29th
/// and the 30th. Paris traded on the 24th and the 28th, Oslo only on the 28th, and no closing file was kept. Each
/// skipped session is reported once whatever restarts, never as a live failure, and its daily bars are filled only
/// from complete readings whose own capture proves them.
/// </summary>
public class DelayedTradeSkippedSessionTests : IDisposable
{
    private static readonly EquityMarket Paris = EquityMarketCatalog.TryGet("euronext-paris");
    private static readonly EquityMarket Oslo = EquityMarketCatalog.TryGet("euronext-oslo");

    private static readonly DateOnly Dec23 = new(2026, 12, 23);
    private static readonly DateOnly Dec24 = new(2026, 12, 24);
    private static readonly DateOnly Dec28 = new(2026, 12, 28);
    private static readonly DateOnly Dec29 = new(2026, 12, 29);
    private static readonly DateOnly Dec30 = new(2026, 12, 30);

    private static readonly DelayedTradePlan SettlePlan = new(false, true, false, false);
    private static readonly DelayedTradePlan IntradayPlan = new(true, false, false, false);

    private readonly string _cacheRoot = Path.Combine(
        Path.GetTempPath(),
        $"skipped-session-test-{Guid.NewGuid():N}"
    );

    public void Dispose() => DropKeptFiles();

    private static readonly DateOnly Dec31 = new(2026, 12, 31);

    private static readonly DelayedTradePlan RetryPlan = new(
        false,
        false,
        false,
        false,
        RetryKeptFallback: true
    );

    // Trades every session, so its reading of a skipped one is replaced by the next.
    private static readonly Trade Total = new("FR0000120271", "XPAR", 55.1m, 100);

    // Trades on the 24th alone, so its reading of that session survives: 40 lit shares and 25 dark ones.
    private static readonly Trade[] Quiet =
    [
        new("FR0000131104", "XPAR", 60.5m, 25),
        new("FR0000131104", "XPAR", 61.25m, 15),
        new("FR0000131104", "XPAR", 61m, 25, Mechanism: "3"),
    ];

    private sealed record Trade(
        string Isin,
        string Venue,
        decimal Price,
        decimal Quantity,
        string Mechanism = "1",
        string Id = null,
        string Modification = "-"
    );

    private sealed class VenueSource : IDelayedTradeSource
    {
        private readonly EuronextDelayedTradeSource _inner = new(new HttpClient());

        public Func<string, DelayedTradeWindow, DelayedTradeFile> OnFetch { get; set; }
        public string SourceKey => EuronextDelayedTradeTerms.SourceKey;
        public DelayedTradeAttribution Attribution => EuronextDelayedTradeTerms.Attribution;

        public Task<DelayedTradeFile> Fetch(
            string locationCode,
            DelayedTradeWindow window,
            CancellationToken cancellationToken
        ) => Task.FromResult(OnFetch(locationCode, window));

        public IEnumerable<DelayedTradePrint> Parse(
            DelayedTradeFile served,
            DelayedTradeParseCounters counters
        ) => _inner.Parse(served, counters);
    }

    private void DropKeptFiles()
    {
        if (Directory.Exists(_cacheRoot))
            Directory.Delete(_cacheRoot, recursive: true);
    }

    private static DateTime Utc(DateOnly day, int hour, int minute = 0) =>
        day.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Utc);

    private static Trade TradeOf(EquityMarket market) =>
        market == Paris ? Total : new Trade("NO0010096985", "XOSL", 251.4m, 100);

    private static DelayedTradeFile DayFile(
        EquityMarket market,
        DateOnly day,
        DelayedTradeWindow window,
        DateTime fetchedAt,
        params Trade[] trades
    )
    {
        var header =
            "(c) 2025 Euronext N.V. All Rights Reserved.\n"
            + "TradingDateTime,PublicationDateTime,MifidInstrumentID,MifidPrice,MifidQuantity,MifidPriceNotation,MifidCurrency,MmtMarketMechanism,MmtNegotiationIndicator,MmtModificationIndicator,MmtBenchMarkIndicator,MmtContributionToPrice,MmtAlgorithmicIndicator,MmtPublicationMode,Venue,ThirdCountryTradingVenueExecution,TradeUniqueIdentifier,MissingPrice,MmtContingentTransactionIndicator,VenueOfPublication\n";
        var rows = (trades.Length == 0 ? [TradeOf(market)] : trades).Select(
            (trade, index) =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"\"{day:yyyy-MM-dd}T10:00:{index:00}.000000Z\",\"{day:yyyy-MM-dd}T10:00:{index:00}.100000Z\",\"{trade.Isin}\",\"{trade.Price:0.0000000}\",\"{trade.Quantity:0.0}\",\"MONE\",\"{market.Currency}\",\"{trade.Mechanism}\",\"-\",\"{trade.Modification}\",\"-\",\"-\",\"-\",\"-\",\"{trade.Venue}\",\"\",\"{trade.Id ?? $"T-{day:yyyyMMdd}-{index}"}\",\"\",\"-\",\"{trade.Venue}\"\n"
                )
        );
        return TradesFixture.Served(
            TradesFixture.Zip(header + string.Concat(rows)),
            window,
            fetchedAt,
            market.DelayedTradeLocationCode
        );
    }

    private DelayedTradeDbFixture Database(VenueSource source)
    {
        var db = new DelayedTradeDbFixture(services =>
        {
            services.AddSingleton<IDelayedTradeSource>(source);
            services.AddSingleton(Options.Create(ScraperOptions()));
            services.AddScoped<DelayedTradeImportService>();
        });
        db.SeedListing("TTE", "FR0000120271", mic: "XPAR", country: "FR");
        db.SeedListing("EQNR", "NO0010096985", mic: "XOSL", country: "NO", currency: "NOK");
        using var context = db.NewContext();
        foreach (var market in new[] { Paris, Oslo })
            context.Add(new EquityMarketRegistration { Code = market.Code });
        context.SaveChanges();
        return db;
    }

    private DelayedTradeScraperOptions ScraperOptions() =>
        new() { PartCacheDirectory = _cacheRoot, ClosingSessionRetentionDays = 10 };

    // One worker process: what it remembers about each market is seeded from the database, as after a restart.
    private sealed class Process(
        DelayedTradeDbFixture db,
        VenueSource source,
        DelayedTradeScraperWorker worker
    )
    {
        private readonly Dictionary<string, DelayedTradeMarketState> _states = [];

        public DelayedTradeMarketState State(EquityMarket market) => _states[market.Code];

        public async Task Settle(EquityMarket market, DateOnly served, DateTime utcNow)
        {
            source.OnFetch = (_, window) => DayFile(market, served, window, utcNow);
            await Run(market, SettlePlan, utcNow);
        }

        public async Task Poll(
            EquityMarket market,
            DateOnly session,
            DateTime utcNow,
            params Trade[] trades
        )
        {
            source.OnFetch = (_, window) => DayFile(market, session, window, utcNow, trades);
            await Run(market, IntradayPlan, utcNow);
        }

        public async Task Run(EquityMarket market, DelayedTradePlan plan, DateTime utcNow)
        {
            if (!_states.TryGetValue(market.Code, out var state))
            {
                state = _states[market.Code] = new DelayedTradeMarketState();
                await worker.SeedMarketState(market, state, utcNow, CancellationToken.None);
            }
            await worker.RunMarket(market, plan, state, utcNow, CancellationToken.None);
        }

        public string LastError(EquityMarket market)
        {
            using var context = db.NewContext();
            return context
                .Set<EquityMarketRegistration>()
                .Single(row => row.Code == market.Code)
                .DelayedTradesLastError;
        }
    }

    private Process Start(DelayedTradeDbFixture db, VenueSource source) =>
        new(
            db,
            source,
            new DelayedTradeScraperWorker(
                db.ScopeFactory,
                Options.Create(ScraperOptions()),
                new ErrorReporter(db.ScopeFactory, NullLogger<ErrorReporter>.Instance),
                NullLogger<DelayedTradeScraperWorker>.Instance
            )
        );

    private static List<Error> Errors(DelayedTradeDbFixture db)
    {
        using var context = db.NewContext();
        return context.Set<Error>().ToList();
    }

    [Fact]
    public async Task FreshFileAfterSkippedSessions_ReportsEachGapOnceAcrossRestarts_AndLeavesNoLiveFailure()
    {
        var source = new VenueSource();
        var db = Database(source);
        var process = Start(db, source);
        await process.Settle(Paris, Dec23, Utc(Dec24, 5));
        await process.Settle(Oslo, Dec23, Utc(Dec24, 5));
        await process.Poll(Paris, Dec24, Utc(Dec24, 11));
        await process.Poll(Paris, Dec28, Utc(Dec28, 11));
        await process.Poll(Oslo, Dec28, Utc(Dec28, 11));

        // The file is still the 23rd's: a live failure on both markets.
        foreach (var market in new[] { Paris, Oslo })
        {
            await process.Settle(market, Dec23, Utc(Dec29, 9));
            process.LastError(market).Should().Contain("stale previous-session file");
        }
        var beforeTheRoll = Errors(db).Count;
        Gaps(db).Should().BeEmpty("the file may still flip to a lost session");

        foreach (var (served, now) in new[] { (Dec29, Utc(Dec30, 9)), (Dec30, Utc(Dec30, 23, 45)) })
        foreach (var market in new[] { Paris, Oslo })
        {
            await process.Settle(market, served, now);
            process.LastError(market).Should().BeNull("the file is fresh");
        }
        var gaps = GapReports(db);
        gaps.Select(error => (error.Context, error.Message.Split(' ')[2]))
            .Should()
            .BeEquivalentTo([
                ($"DelayedTradesGap({Paris.Code})", "2026-12-24"),
                ($"DelayedTradesGap({Paris.Code})", "2026-12-28"),
                ($"DelayedTradesGap({Oslo.Code})", "2026-12-28"),
            ]);
        gaps.Should().OnlyContain(error => error.Message.Contains("moved on to 2026-12-29"));

        foreach (var hour in new[] { 6, 9, 12 })
        {
            var restarted = Start(db, source);
            foreach (var market in new[] { Paris, Oslo })
            {
                await restarted.Settle(market, Dec30, Utc(new DateOnly(2026, 12, 31), hour));
                restarted.LastError(market).Should().BeNull();
            }
        }
        // The sessions leave the retention window inside one process: an acknowledged gap expires silently.
        var expiring = Start(db, source);
        await expiring.Settle(Paris, Dec30, Utc(new DateOnly(2027, 1, 3), 9));
        await expiring.Settle(Paris, Dec30, Utc(new DateOnly(2027, 1, 8), 9));
        expiring.State(Paris).OwedSessions.Should().BeEmpty();
        Errors(db).Should().HaveCount(beforeTheRoll + gaps.Count, "no gap is reported again");
        using var context = db.NewContext();
        context
            .Set<DelayedTradeImportPartition>()
            .Where(row => row.Dataset == DelayedTradeDataset.SettledBars)
            .Select(row => row.PartitionDate)
            .Distinct()
            .Should()
            .BeEquivalentTo([Dec23, Dec29, Dec30], "a gap is never a settled session");
    }

    private static List<Error> GapReports(DelayedTradeDbFixture db) =>
        Errors(db)
            .Where(error => error.Context.StartsWith("DelayedTradesGap(", StringComparison.Ordinal))
            .ToList();

    private static List<DelayedTradeImportPartition> Gaps(DelayedTradeDbFixture db)
    {
        using var context = db.NewContext();
        return context
            .Set<DelayedTradeImportPartition>()
            .Where(row => row.Dataset == DelayedTradeDataset.SessionGap)
            .OrderBy(row => row.ScopeKey)
            .ThenBy(row => row.PartitionDate)
            .ToList();
    }

    private static void Change(DelayedTradeDbFixture db, Action<DbContext> change)
    {
        using var context = db.NewContext();
        change(context);
        context.SaveChanges();
    }

    // Paris through the 28th: the 24th's last poll ran after the close and no closing file outlived it.
    private async Task<(Process Process, EquityListing Listing)> SkipThe24th(
        DelayedTradeDbFixture db,
        VenueSource source
    )
    {
        var issuer = db.SeedListing("BNP", "FR0000131104", mic: "XPAR", country: "FR");
        var process = Start(db, source);
        await process.Settle(Paris, Dec23, Utc(Dec24, 5));
        await process.Poll(Paris, Dec24, Utc(Dec24, 17), [Total, .. Quiet]);
        DropKeptFiles();
        await process.Poll(Paris, Dec28, Utc(Dec28, 11));
        return (process, db.ListingOf(issuer));
    }

    [Fact]
    public async Task SkippedSession_FillsSurvivingReadingProvisionally_UntilItsOwnFileSettlesIt()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);

        await process.Settle(Paris, Dec29, Utc(Dec30, 9));

        var bar = db.Prices(listing.Id).Should().ContainSingle().Subject;
        (bar.Date, bar.Open, bar.High, bar.Low, bar.Close, bar.AdjustedClose)
            .Should()
            .Be((Dec24, 60.5m, 61.25m, 60.5m, 61.25m, 61.25m));
        bar.Volume.Should().Be(65, "the session's whole volume, not the lit part");
        bar.SourceTicker.Should().Be("XPAR:FR0000131104");
        var gap = Gaps(db).Single(row => row.PartitionDate == Dec24);
        (gap.MatchedCount, gap.BarsInserted, gap.BarsUnsettled).Should().Be((1, 1, 0));
        GapReports(db)
            .Single(error => error.Message.Contains("session 2026-12-24"))
            .Message.Should()
            .Contain("1 missing daily bar(s) filled provisionally")
            .And.Contain("minute bars stay missing");
        var reports = Errors(db).Count;

        // The venue serves the skipped session after all, with a larger closing trade.
        source.OnFetch = (_, window) =>
            DayFile(
                Paris,
                Dec24,
                window,
                Utc(Dec30, 12),
                [Total, .. Quiet, Quiet[1] with { Quantity = 500 }]
            );
        await process.Run(Paris, SettlePlan, Utc(Dec30, 12));

        db.Prices(listing.Id).Should().ContainSingle().Which.Volume.Should().Be(565);
        Gaps(db).Select(row => row.PartitionDate).Should().Equal([Dec28], "the 24th recovered");
        process.State(Paris).OwedSessions.Should().NotContain(Dec24).And.Contain(Dec28);
        Errors(db).Should().HaveCount(reports);
    }

    [Theory]
    [InlineData("incomplete reading")]
    [InlineData("reading of another source")]
    [InlineData("capture with another hash")]
    [InlineData("capture of another file")]
    [InlineData("capture of another session")]
    [InlineData("previous-session capture")]
    [InlineData("inactive listing")]
    [InlineData("unverified listing")]
    [InlineData("listing in another currency")]
    [InlineData("listing in another unit")]
    [InlineData("ISIN claimed twice")]
    [InlineData("split on the session")]
    [InlineData("split since")]
    [InlineData("dividend since")]
    [InlineData("feed on another split basis")]
    [InlineData("neighbours on different adjustments")]
    [InlineData("adjusted series without a later bar")]
    [InlineData("impossible candle")]
    [InlineData("no volume")]
    public async Task SkippedSession_UnprovenReading_IsReportedAndNeverFilled(string defect)
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        var issuerId = listing.Security.EquityIssuerId;
        if (defect == "ISIN claimed twice")
            db.SeedListing("BNP2", "FR0000131104", mic: "XPAR", country: "FR");
        if (defect == "feed on another split basis")
        {
            db.SeedPrice(listing, Dec23, 30.2m, "BNP");
            db.SeedPrice(listing, Dec28, 30.4m, "BNP");
        }
        if (defect == "neighbours on different adjustments")
        {
            db.SeedPrice(listing, Dec23, 60m, "BNP", adjustedClose: 58.8m);
            db.SeedPrice(listing, Dec28, 61m, "BNP");
        }
        if (defect == "adjusted series without a later bar")
            db.SeedPrice(listing, Dec23, 60m, "BNP", adjustedClose: 58.8m);
        var stored = db.Prices(listing.Id).Count;
        Change(
            db,
            context =>
            {
                var reading = context
                    .Set<LatestDelayedTrade>()
                    .Single(row => row.EquityListingId == listing.Id);
                var capture = context
                    .Set<DelayedTradeFileCapture>()
                    .Single(row =>
                        row.Window == DelayedTradeWindow.CurrentSession && row.SessionDate == Dec24
                    );
                var tracked = context.Set<EquityListing>().Single(row => row.Id == listing.Id);
                switch (defect)
                {
                    case "incomplete reading":
                        reading.IsSessionComplete = false;
                        break;
                    case "reading of another source":
                        reading.SourceKey = "elsewhere";
                        break;
                    case "capture with another hash":
                        capture.Sha256 = new string('0', 64);
                        break;
                    case "capture of another file":
                        capture.SourceUrl += "?other";
                        break;
                    case "capture of another session":
                        // The 24th is still seen by an earlier poll whose file is not the reading's.
                        context.Add(SeenEarlier(capture));
                        capture.SessionDate = Dec23;
                        break;
                    case "previous-session capture":
                        context.Add(SeenEarlier(capture));
                        capture.Window = DelayedTradeWindow.PreviousSession;
                        break;
                    case "inactive listing":
                        tracked.Active = false;
                        break;
                    case "unverified listing":
                        tracked.IdentityState = EquityIdentityState.Legacy;
                        break;
                    case "listing in another currency":
                        tracked.TradingCurrency = "USD";
                        break;
                    case "listing in another unit":
                        tracked.QuoteUnitMultiplier = 0.01m;
                        break;
                    case "split on the session":
                    case "split since":
                        context.Add(
                            new StockSplit
                            {
                                EquityIssuerId = issuerId,
                                EffectiveDate = defect == "split since" ? Dec29 : Dec24,
                                Numerator = 2,
                                Denominator = 1,
                            }
                        );
                        break;
                    case "dividend since":
                        context.Add(
                            new CashDividend
                            {
                                EquityIssuerId = issuerId,
                                ExDate = Dec28,
                                AmountPerShare = 1.2m,
                            }
                        );
                        break;
                    case "impossible candle":
                        reading.SessionLow = reading.LastPrice + 1;
                        break;
                    case "no volume":
                        reading.Volume = 0;
                        break;
                }
            }
        );

        await process.Settle(Paris, Dec29, Utc(Dec30, 9));

        db.Prices(listing.Id).Should().HaveCount(stored).And.NotContain(bar => bar.Date == Dec24);
        GapReports(db)
            .Should()
            .ContainSingle(error => error.Message.Contains("session 2026-12-24"));
        Gaps(db)
            .Single(row => row.PartitionDate == Dec24)
            .BarsUnsettled.Should()
            .Be(0, "a refusal is final, not a failure to retry");
        process.LastError(Paris).Should().BeNull();
    }

    private static DelayedTradeFileCapture SeenEarlier(DelayedTradeFileCapture capture) =>
        new()
        {
            SourceKey = capture.SourceKey,
            LocationCode = capture.LocationCode,
            MarketCode = capture.MarketCode,
            Window = DelayedTradeWindow.CurrentSession,
            Outcome = capture.Outcome,
            SourceUrl = capture.SourceUrl,
            TermsUrl = capture.TermsUrl,
            Sha256 = new string('1', 64),
            Bytes = capture.Bytes,
            Rows = capture.Rows,
            SessionDate = Dec24,
            FetchedAtUtc = Utc(Dec24, 11),
        };

    [Theory]
    [InlineData("BNP", 1_000)]
    [InlineData("BNP", 0)]
    [InlineData("XPAR:FR0000131104", 40)]
    public async Task SkippedSession_StoredBarOfAnyOwner_IsLeftAsItIs(string owner, long volume)
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        db.SeedPrice(listing, Dec24, 60m, owner, volume);

        await process.Settle(Paris, Dec29, Utc(Dec30, 9));

        var bar = db.Prices(listing.Id).Should().ContainSingle().Subject;
        (bar.Close, bar.Volume, bar.SourceTicker).Should().Be((60m, volume, owner));
        Gaps(db).Should().OnlyContain(gap => gap.BarsInserted == 0);
    }

    [Fact]
    public async Task SkippedSession_BetweenBarsOfOneAdjustment_TakesThatAdjustment()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        db.SeedPrice(listing, Dec23, 60m, "BNP", adjustedClose: 57m);
        db.SeedPrice(listing, Dec28, 62m, "BNP", volume: 0, adjustedClose: 58.9m);

        await process.Settle(Paris, Dec29, Utc(Dec30, 9));

        db.Prices(listing.Id).Single(bar => bar.Date == Dec24).AdjustedClose.Should().Be(58.1875m);
    }

    [Fact]
    public async Task SkippedSession_OneFailedBar_LeavesTheOthersFilled_AndIsRetriedWithoutTheVenue()
    {
        var source = new VenueSource();
        var db = Database(source);
        var other = db.ListingOf(db.SeedListing("AI", "FR0000120073", mic: "XPAR", country: "FR"));
        var issuer = db.SeedListing("BNP", "FR0000131104", mic: "XPAR", country: "FR");
        var listing = db.ListingOf(issuer);
        var process = Start(db, source);
        await process.Settle(Paris, Dec23, Utc(Dec24, 5));
        await process.Poll(
            Paris,
            Dec24,
            Utc(Dec24, 17),
            [Total, .. Quiet, new Trade("FR0000120073", "XPAR", 160m, 10)]
        );
        DropKeptFiles();
        db.BeforeSave = context =>
        {
            if (
                context
                    .ChangeTracker.Entries<EquityDailyStockPrice>()
                    .Any(entry => entry.Entity.EquityListingId == listing.Id)
            )
                throw new TimeoutException("simulated command timeout");
        };

        await process.Settle(Paris, Dec29, Utc(Dec30, 9));

        db.Prices(other.Id).Should().ContainSingle(bar => bar.Date == Dec24);
        db.Prices(listing.Id).Should().BeEmpty();
        Gaps(db).Single().BarsUnsettled.Should().Be(1);
        process.LastError(Paris).Should().Contain("simulated command timeout");
        process.State(Paris).GapWorkPending.Should().BeTrue();
        Errors(db).Should().ContainSingle(error => error.Context.StartsWith("SessionGap("));

        db.BeforeSave = null;
        source.OnFetch = (_, _) => throw new InvalidOperationException("no venue request is due");
        await process.Run(Paris, RetryPlan, Utc(Dec30, 10));

        db.Prices(listing.Id).Should().ContainSingle(bar => bar.Date == Dec24);
        var gap = Gaps(db).Single();
        (gap.BarsInserted, gap.BarsUnsettled).Should().Be((3, 0));
        process.LastError(Paris).Should().BeNull();
        process.State(Paris).GapWorkPending.Should().BeFalse();
        GapReports(db).Should().ContainSingle("the retry reports nothing again");
    }

    [Fact]
    public async Task SkippedSession_FailedAcknowledgement_StoresNeitherReportNorGap_AndIsRetried()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, _) = await SkipThe24th(db, source);
        db.BeforeSave = context =>
        {
            if (
                context
                    .ChangeTracker.Entries<DelayedTradeImportPartition>()
                    .Any(entry =>
                        entry.Entity.Dataset == DelayedTradeDataset.SessionGap
                        && entry.Entity.PartitionDate == Dec24
                    )
            )
                throw new DbUpdateException("simulated lost connection");
        };

        await process.Settle(Paris, Dec29, Utc(Dec30, 9));

        Gaps(db).Select(gap => gap.PartitionDate).Should().Equal([Dec28], "one day fails alone");
        GapReports(db).Should().ContainSingle().Which.Message.Should().Contain("2026-12-28");
        process.LastError(Paris).Should().Contain("2026-12-24 could not be recorded");

        db.BeforeSave = null;
        await process.Run(Paris, RetryPlan, Utc(Dec30, 10));

        Gaps(db).Should().HaveCount(2);
        GapReports(db).Should().HaveCount(2);
        process.LastError(Paris).Should().BeNull();
    }

    [Fact]
    public async Task ExpiredSession_FailedAcknowledgement_IsReportedOnceOnTheRetry()
    {
        var source = new VenueSource();
        var db = Database(source);
        var process = Start(db, source);
        await process.Settle(Paris, Dec23, Utc(Dec24, 5));
        await process.Poll(Paris, Dec24, Utc(Dec24, 11));
        db.BeforeSave = context =>
        {
            if (
                context
                    .ChangeTracker.Entries<DelayedTradeImportPartition>()
                    .Any(entry => entry.Entity.Dataset == DelayedTradeDataset.SessionGap)
            )
                throw new DbUpdateException("simulated lost connection");
        };
        var expired = new DateOnly(2027, 1, 5);

        await process.Settle(Paris, Dec23, Utc(expired, 9));
        Gaps(db).Should().BeEmpty();
        process.State(Paris).GapWorkPending.Should().BeTrue();
        db.BeforeSave = null;
        await process.Run(Paris, RetryPlan, Utc(expired, 10));
        await process.Run(Paris, RetryPlan, Utc(expired, 11));
        await Start(db, source).Settle(Paris, Dec23, Utc(expired, 12));

        Errors(db)
            .Should()
            .ContainSingle(error => error.Message.Contains("2026-12-24 expired unsettled"));
        Gaps(db).Select(gap => gap.PartitionDate).Should().Equal(Dec24);
        process.State(Paris).UnacknowledgedExpiredSessions.Should().BeEmpty();
    }

    [Fact]
    public async Task AcknowledgedGap_NeverMasksALaterLiveFailure()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, _) = await SkipThe24th(db, source);
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        await process.Poll(Paris, Dec30, Utc(Dec30, 11));
        process.LastError(Paris).Should().BeNull();

        // The file stops on the 29th while the 30th traded.
        await process.Settle(Paris, Dec29, Utc(Dec31, 9));

        process
            .LastError(Paris)
            .Should()
            .Contain("no kept closing file for 2026-12-30")
            .And.NotContain("2026-12-24");
        Errors(db)
            .Should()
            .ContainSingle(error =>
                error.Context == $"DelayedTradesStale({Paris.Code})"
                && error.Message.Contains("2026-12-30")
            );

        // A refused request on a market with an acknowledged gap reaches its row as well.
        source.OnFetch = (_, _) => throw new HttpRequestException("403 Forbidden");
        await process.Run(Paris, SettlePlan, Utc(Dec31, 10));
        process.LastError(Paris).Should().Contain("403 Forbidden");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LaterSession_FromAKeptFileOrWithoutACompanion_DoesNotPassTheLostOne(
        bool fromKeptFile
    )
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        if (fromKeptFile)
        {
            // The previous-session file still holds the 23rd; the 28th settles from its closing file.
            await process.Poll(Paris, Dec28, Utc(Dec28, 17));
            await process.Settle(Paris, Dec23, Utc(Dec29, 9));
        }
        else
        {
            source.OnFetch = (_, window) =>
                TradesFixture.WithFunds(
                    DayFile(Paris, Dec29, window, Utc(Dec30, 9)),
                    TradesFixture.FundsFailing(new HttpRequestException("503"))
                );
            await process.Run(Paris, SettlePlan, Utc(Dec30, 9));
        }

        using (var context = db.NewContext())
            context
                .Set<DelayedTradeImportPartition>()
                .Should()
                .Contain(row =>
                    row.Dataset == DelayedTradeDataset.SettledBars && row.PartitionDate > Dec24
                );
        Gaps(db).Should().BeEmpty();
        GapReports(db).Should().BeEmpty();
        db.Prices(listing.Id).Should().BeEmpty("the session's own file can still arrive");
        process.LastError(Paris).Should().NotBeNull();
        Errors(db)
            .Should()
            .Contain(error =>
                error.Context == $"DelayedTradesStale({Paris.Code})"
                && error.Message.Contains("2026-12-24")
            );
    }

    [Fact]
    public async Task AcknowledgedGap_KeptFileThatReturns_SettlesTheSessionAndClearsTheGap()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        new DelayedTradeSessionFileStore(_cacheRoot).Keep(
            Paris.Code,
            Dec24,
            DayFile(
                Paris,
                Dec24,
                DelayedTradeWindow.CurrentSession,
                Utc(Dec24, 18),
                [Total, .. Quiet, Quiet[1] with { Quantity = 500 }]
            ),
            isWhole: true,
            unreadCount: 0
        );

        var restarted = Start(db, source);
        await restarted.Settle(Paris, Dec30, Utc(Dec31, 9));

        db.Prices(listing.Id).Should().ContainSingle().Which.Volume.Should().Be(565);
        Gaps(db).Select(gap => gap.PartitionDate).Should().Equal(Dec28);
        restarted.LastError(Paris).Should().BeNull();
        Errors(db)
            .Should()
            .ContainSingle(error =>
                error.Context == $"DelayedTradesFallback({Paris.Code})"
                && error.Message.Contains("skipped 2026-12-24")
            );
    }

    [Fact]
    public async Task KeptFileThatCannotBeRead_StaysALiveErrorAndIsNotAGap()
    {
        var source = new VenueSource();
        var db = Database(source);
        var process = Start(db, source);
        await process.Settle(Paris, Dec23, Utc(Dec24, 5));
        await process.Poll(Paris, Dec24, Utc(Dec24, 17));
        var manifest = Directory
            .GetFiles(_cacheRoot, "session.json", SearchOption.AllDirectories)
            .Single();

        using (new FileStream(manifest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await process.Settle(Paris, Dec29, Utc(Dec30, 9));

        Gaps(db).Should().BeEmpty();
        process.LastError(Paris).Should().Contain("fallback settle 2026-12-24 failed");
        process.State(Paris).KeptOwedSessions.Should().Contain(Dec24);

        await process.Run(Paris, RetryPlan, Utc(Dec30, 10));

        using var context = db.NewContext();
        context
            .Set<DelayedTradeImportPartition>()
            .Should()
            .Contain(row =>
                row.Dataset == DelayedTradeDataset.SettledBars && row.PartitionDate == Dec24
            );
        process.LastError(Paris).Should().BeNull();
    }

    private static readonly DelayedTradePlan RecheckPlan = new(false, false, true, true);

    // The 24th as its own file states it, every trade of the quiet listing cancelled.
    private static Trade[] QuietCancelled()
    {
        var printed = Quiet.Select((trade, index) => trade with { Id = $"Q-{index}" }).ToArray();
        return [Total, .. printed, .. printed.Select(t => t with { Modification = "CANC" })];
    }

    private static Action<DbContext> FailGapSaves =>
        context =>
        {
            if (
                context
                    .ChangeTracker.Entries<DelayedTradeImportPartition>()
                    .Any(entry =>
                        entry.Entity.Dataset == DelayedTradeDataset.SessionGap
                        && entry.State == EntityState.Added
                    )
            )
                throw new DbUpdateException("simulated lost connection");
        };

    [Fact]
    public async Task ProvisionalBar_CorrectedClose_KeepsTheAdjustmentAndNotTheAdjustedPrice()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        db.SeedPrice(listing, Dec23, 60m, "BNP", adjustedClose: 57m);
        db.SeedPrice(listing, Dec28, 62m, "BNP", adjustedClose: 58.9m);
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        decimal Adjusted() => db.Prices(listing.Id).Single(bar => bar.Date == Dec24).AdjustedClose;
        Adjusted().Should().Be(58.1875m);

        source.OnFetch = (_, window) =>
            DayFile(Paris, Dec24, window, Utc(Dec30, 10), [Total, Quiet[0] with { Price = 62m }]);
        await process.Run(Paris, SettlePlan, Utc(Dec30, 10));
        Adjusted().Should().Be(58.9m);

        // A recheck corrects the settled close once more.
        source.OnFetch = (_, window) =>
            DayFile(Paris, Dec24, window, Utc(Dec30, 12), [Total, Quiet[0] with { Price = 62.5m }]);
        await process.Run(Paris, RecheckPlan, Utc(Dec30, 12));
        Adjusted().Should().Be(59.375m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProvisionalBar_SessionFileWithoutAPriceOfIt_WithdrawsIt(bool cancelled)
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        db.SeedPrice(listing, Dec23, 60m, "BNP");
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        db.Prices(listing.Id).Should().HaveCount(2);

        source.OnFetch = (_, window) =>
            DayFile(
                Paris,
                Dec24,
                window,
                Utc(Dec30, 12),
                cancelled ? QuietCancelled() : [Total, Quiet[2]]
            );
        await process.Run(Paris, SettlePlan, Utc(Dec30, 12));

        db.Prices(listing.Id).Select(bar => bar.Date).Should().Equal([Dec23]);
        Gaps(db).Select(gap => gap.PartitionDate).Should().Equal(Dec28);
        process.LastError(Paris).Should().BeNull();
    }

    [Theory]
    [InlineData("feed took the row over", true)]
    [InlineData("feed stored another row", true)]
    [InlineData("another writer restated the row", true)]
    [InlineData("another writer moved the row to another listing", true)]
    [InlineData("another writer rekeyed the row", true)]
    [InlineData("another writer changed the adjusted close", true)]
    [InlineData("listing no longer matches its prints", false)]
    [InlineData("a row that cannot be read", false)]
    [InlineData("funds file unread", false)]
    [InlineData("funds file missing", false)]
    [InlineData("kept closing file", false)]
    public async Task ProvisionalBar_NotProvablyOursOrNotProvablyAbsent_IsNeverWithdrawn(
        string condition,
        bool gapClears
    )
    {
        var source = new VenueSource();
        var db = Database(source);
        var other = db.ListingOf(db.SeedListing("AI", "FR0000120073", mic: "XPAR", country: "FR"));
        var (process, listing) = await SkipThe24th(db, source);
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        Change(
            db,
            context =>
            {
                var bar = context
                    .Set<EquityDailyStockPrice>()
                    .Single(price => price.EquityListingId == listing.Id);
                switch (condition)
                {
                    case "feed took the row over":
                        bar.SourceTicker = "BNP";
                        break;
                    case "feed stored another row":
                        context.Remove(bar);
                        context.Add(
                            new EquityDailyStockPrice
                            {
                                EquityListingId = listing.Id,
                                SourceTicker = "BNP",
                                Date = Dec24,
                                Open = 60m,
                                High = 60m,
                                Low = 60m,
                                Close = 60m,
                                AdjustedClose = 60m,
                                Volume = 90,
                            }
                        );
                        break;
                    case "another writer restated the row":
                        bar.Volume = 66;
                        break;
                    case "another writer moved the row to another listing":
                        bar.EquityListingId = other.Id;
                        break;
                    case "another writer rekeyed the row":
                        bar.SourceTicker = "XPAR:FR0000120073";
                        break;
                    case "another writer changed the adjusted close":
                        bar.AdjustedClose = 58m;
                        break;
                    case "listing no longer matches its prints":
                        context
                            .Set<EquityListing>()
                            .Single(row => row.Id == listing.Id)
                            .TradingCurrency = "USD";
                        break;
                }
            }
        );
        List<EquityDailyStockPrice> Stored() => [.. db.Prices(listing.Id), .. db.Prices(other.Id)];
        var before = Stored().Should().ContainSingle().Subject;

        var trades = condition switch
        {
            "listing no longer matches its prints" => [Total, .. Quiet],
            "a row that cannot be read" => [.. QuietCancelled(), Quiet[0] with { Isin = "FR" }],
            _ => QuietCancelled(),
        };
        if (condition == "kept closing file")
        {
            new DelayedTradeSessionFileStore(_cacheRoot).Keep(
                Paris.Code,
                Dec24,
                DayFile(
                    Paris,
                    Dec24,
                    DelayedTradeWindow.CurrentSession,
                    Utc(Dec24, 17),
                    QuietCancelled()
                ),
                isWhole: true,
                unreadCount: 0
            );
            await process.Settle(Paris, Dec29, Utc(Dec30, 12));
        }
        else
        {
            source.OnFetch = (_, window) =>
            {
                var file = DayFile(Paris, Dec24, window, Utc(Dec30, 12), trades);
                return condition switch
                {
                    "funds file unread" => TradesFixture.WithFunds(
                        file,
                        TradesFixture.FundsFailing(new HttpRequestException("503"))
                    ),
                    "funds file missing" => TradesFixture.WithFunds(
                        file,
                        TradesFixture.FundsNotServed()
                    ),
                    _ => file,
                };
            };
            await process.Run(Paris, SettlePlan, Utc(Dec30, 12));
        }

        using (var context = db.NewContext())
            context
                .Set<DelayedTradeImportPartition>()
                .Should()
                .Contain(row =>
                    row.Dataset == DelayedTradeDataset.SettledBars && row.PartitionDate == Dec24
                );
        Stored()
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(before, options => options.Excluding(bar => bar.Listing));
        Gaps(db)
            .Any(gap => gap.PartitionDate == Dec24)
            .Should()
            .Be(!gapClears, "a gap stands while a provisional bar is unproven");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpiredSession_RestartBeforeTheRetry_StillReportsIt_AndNoOlderSession(
        bool keptFile
    )
    {
        var source = new VenueSource();
        var db = Database(source);
        var process = Start(db, source);
        await process.Settle(Paris, Dec23, Utc(Dec24, 5));
        await process.Poll(Paris, Dec24, Utc(Dec24, keptFile ? 17 : 11));
        Change(
            db,
            context =>
            {
                var capture = context
                    .Set<DelayedTradeFileCapture>()
                    .Single(row => row.SessionDate == Dec24);
                var older = SeenEarlier(capture);
                older.SessionDate = new DateOnly(2026, 12, 1);
                older.FetchedAtUtc = Utc(new DateOnly(2026, 12, 1), 11);
                context.Add(older);
            }
        );
        var expired = new DateOnly(2027, 1, 5);
        db.BeforeSave = FailGapSaves;
        await process.Settle(Paris, Dec23, Utc(expired, 9));
        Gaps(db).Should().BeEmpty();
        db.BeforeSave = null;

        await Start(db, source).Settle(Paris, Dec23, Utc(expired, 10));
        await Start(db, source).Settle(Paris, Dec23, Utc(expired, 11));

        Errors(db)
            .Where(error => error.Message.Contains("expired unsettled"))
            .Should()
            .ContainSingle()
            .Which.Message.Should()
            .Contain("2026-12-24");
        Gaps(db).Select(gap => gap.PartitionDate).Should().Equal(Dec24);
    }

    [Fact]
    public async Task OwedSession_ExpiringWhileNoWorkerRuns_IsReportedOnceByTheNext()
    {
        var source = new VenueSource();
        var db = Database(source);
        var process = Start(db, source);
        await process.Settle(Paris, Dec23, Utc(Dec24, 5));
        await process.Poll(Paris, Dec24, Utc(Dec24, 11));
        await process.Settle(Paris, Dec23, Utc(Dec29, 9));

        await Start(db, source).Settle(Paris, Dec23, Utc(new DateOnly(2027, 1, 5), 9));
        await Start(db, source).Settle(Paris, Dec23, Utc(new DateOnly(2027, 1, 5), 10));

        Errors(db)
            .Should()
            .ContainSingle(error => error.Message.Contains("2026-12-24 expired unsettled"));
    }

    [Fact]
    public async Task AcknowledgedGap_LaterMarkerTurnedPartial_StaysHistorical()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, _) = await SkipThe24th(db, source);
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        var reported = GapReports(db).Count;
        source.OnFetch = (_, window) =>
            TradesFixture.WithFunds(
                DayFile(Paris, Dec29, window, Utc(Dec30, 12)),
                TradesFixture.FundsFailing(new HttpRequestException("503 funds"))
            );

        foreach (var worker in new[] { process, Start(db, source) })
        {
            await worker.Run(Paris, RecheckPlan, Utc(Dec30, 12));

            worker.State(Paris).StaleNotice.Should().BeNull();
            worker.LastError(Paris).Should().Contain("503 funds").And.NotContain("2026-12-24");
        }
        Errors(db).Should().NotContain(error => error.Context.StartsWith("DelayedTradesStale("));
        GapReports(db).Should().HaveCount(reported);
    }

    [Fact]
    public async Task SkippedSession_AcknowledgementFailsAfterTheFill_RetryReportsWhatWasFilled()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        db.BeforeSave = FailGapSaves;
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        db.Prices(listing.Id).Should().ContainSingle();
        Gaps(db).Should().BeEmpty();
        db.BeforeSave = null;

        await Start(db, source).Settle(Paris, Dec29, Utc(Dec30, 10));

        Gaps(db).Single(gap => gap.PartitionDate == Dec24).BarsInserted.Should().Be(1);
        var report = GapReports(db).Single(error => error.Message.Contains("session 2026-12-24"));
        report.Message.Should().Contain("1 missing daily bar(s) filled provisionally");
        report.Message.Should().Contain("daily bars already stored are unchanged");
    }

    private static DelayedTradeFile OwnFile(
        DelayedTradeWindow window,
        DateTime utcNow,
        Trade[] trades,
        Func<DelayedTradeFile, DelayedTradeFile> funds = null
    )
    {
        var file = DayFile(Paris, Dec24, window, utcNow, trades);
        return funds == null ? file : TradesFixture.WithFunds(file, funds);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("whole")]
    [InlineData("kept")]
    public async Task ProvisionalBar_ConfirmedThenCancelledByACompleteFile_IsWithdrawn(string first)
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        db.SeedPrice(listing, Dec23, 60m, "BNP");
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        Trade[] corrected = [Total, .. Quiet, Quiet[1] with { Quantity = 500 }];
        if (first == "kept")
        {
            new DelayedTradeSessionFileStore(_cacheRoot).Keep(
                Paris.Code,
                Dec24,
                OwnFile(DelayedTradeWindow.CurrentSession, Utc(Dec24, 17), corrected),
                isWhole: true,
                unreadCount: 0
            );
            await process.Settle(Paris, Dec29, Utc(Dec30, 10));
        }
        else
        {
            source.OnFetch = (_, window) =>
                OwnFile(
                    window,
                    Utc(Dec30, 10),
                    corrected,
                    first == "partial"
                        ? TradesFixture.FundsFailing(new HttpRequestException("503"))
                        : null
                );
            await process.Run(Paris, SettlePlan, Utc(Dec30, 10));
        }
        db.Prices(listing.Id).Single(bar => bar.Date == Dec24).Volume.Should().Be(565);
        Gaps(db)
            .Any(gap => gap.PartitionDate == Dec24)
            .Should()
            .Be(first == "partial", "a session read partly is still a gap");

        source.OnFetch = (_, window) => OwnFile(window, Utc(Dec30, 12), QuietCancelled());
        await process.Run(Paris, RecheckPlan, Utc(Dec30, 12));

        var left = db.Prices(listing.Id).Should().ContainSingle().Subject;
        (left.Date, left.SourceTicker).Should().Be((Dec23, "BNP"));
        Gaps(db).Should().NotContain(gap => gap.PartitionDate == Dec24);
    }

    [Fact]
    public async Task ProvisionalBar_ConfirmedPartly_ThenMissingFromAFileThatProvesNothing_KeepsTheGap()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        source.OnFetch = (_, window) =>
            OwnFile(
                window,
                Utc(Dec30, 10),
                [Total, .. Quiet],
                TradesFixture.FundsFailing(new HttpRequestException("503"))
            );
        await process.Run(Paris, SettlePlan, Utc(Dec30, 10));

        source.OnFetch = (_, window) =>
            OwnFile(window, Utc(Dec30, 12), QuietCancelled(), TradesFixture.FundsNotServed());
        await process.Run(Paris, RecheckPlan, Utc(Dec30, 12));

        db.Prices(listing.Id).Should().ContainSingle();
        Gaps(db).Should().Contain(gap => gap.PartitionDate == Dec24);

        source.OnFetch = (_, window) => OwnFile(window, Utc(Dec30, 14), QuietCancelled());
        await process.Run(Paris, RecheckPlan, Utc(Dec30, 14));

        db.Prices(listing.Id).Should().BeEmpty();
        Gaps(db).Should().NotContain(gap => gap.PartitionDate == Dec24);
    }

    [Fact]
    public async Task ProvisionalBar_AdjustedElsewhere_TakesCorrectionsAndIsNeverWithdrawn()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, listing) = await SkipThe24th(db, source);
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        Change(
            db,
            context =>
                context
                    .Set<EquityDailyStockPrice>()
                    .Single(price => price.EquityListingId == listing.Id)
                    .AdjustedClose = 58.1875m
        );
        source.OnFetch = (_, window) =>
            OwnFile(window, Utc(Dec30, 10), [Total, Quiet[0] with { Price = 62m }]);
        await process.Run(Paris, SettlePlan, Utc(Dec30, 10));
        db.Prices(listing.Id).Single().AdjustedClose.Should().Be(58.9m);

        source.OnFetch = (_, window) => OwnFile(window, Utc(Dec30, 12), QuietCancelled());
        await process.Run(Paris, RecheckPlan, Utc(Dec30, 12));

        db.Prices(listing.Id).Should().ContainSingle().Which.AdjustedClose.Should().Be(58.9m);
    }

    [Fact]
    public async Task BarTheSettlementItselfInserted_CancelledLater_IsLeftToTheOrdinaryRules()
    {
        var source = new VenueSource();
        var db = Database(source);
        var (process, _) = await SkipThe24th(db, source);
        await process.Settle(Paris, Dec29, Utc(Dec30, 9));
        source.OnFetch = (_, window) => OwnFile(window, Utc(Dec30, 10), [Total, .. Quiet]);
        await process.Run(Paris, SettlePlan, Utc(Dec30, 10));

        source.OnFetch = (_, window) => OwnFile(window, Utc(Dec30, 12), Quiet);
        await process.Run(Paris, RecheckPlan, Utc(Dec30, 12));

        using var context = db.NewContext();
        context
            .Set<EquityDailyStockPrice>()
            .Where(price => price.Date == Dec24)
            .Select(price => price.SourceTicker)
            .Should()
            .BeEquivalentTo("XPAR:FR0000120271", "XPAR:FR0000131104");
    }
}
