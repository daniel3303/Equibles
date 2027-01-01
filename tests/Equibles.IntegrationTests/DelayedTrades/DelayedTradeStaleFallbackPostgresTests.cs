using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.DelayedTrades.BusinessLogic;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.BusinessLogic.Schedule;
using Equibles.DelayedTrades.BusinessLogic.SkippedSessions;
using Equibles.DelayedTrades.Data.Models;
using Equibles.DelayedTrades.HostedService;
using Equibles.DelayedTrades.Repositories;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.EquityMarkets.Data.Models;
using Equibles.EquityMarkets.Repositories;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Errors.Repositories;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Euronext.DelayedTrades;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Equibles.IntegrationTests.DelayedTrades;

[Collection(ParadeDbCollection.Name)]
public class DelayedTradeStaleFallbackPostgresTests(ParadeDbFixture fixture)
    : IAsyncLifetime,
        IDisposable
{
    private static readonly EquityMarket Lisbon = EquityMarketCatalog.TryGet("euronext-lisbon");

    private readonly string _cacheRoot = Path.Combine(
        Path.GetTempPath(),
        $"pg-stale-fallback-test-{Guid.NewGuid():N}"
    );

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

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
        public string SourceKey => EuronextDelayedTradeTerms.SourceKey;
        public DelayedTradeAttribution Attribution => EuronextDelayedTradeTerms.Attribution;

        public Task<DelayedTradeFile> Fetch(
            string locationCode,
            DelayedTradeWindow window,
            CancellationToken cancellationToken
        ) => Task.FromResult(OnFetch(window));

        public IEnumerable<DelayedTradePrint> Parse(
            DelayedTradeFile served,
            DelayedTradeParseCounters counters
        ) => OnParse != null ? OnParse(served, counters) : _inner.Parse(served, counters);
    }

    private ServiceProvider BuildServices(
        IDelayedTradeSource source,
        DelayedTradeScraperOptions options,
        IDelayedTradeSessionSink sink = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => fixture.CreateDbContext());
        services.AddScoped<EquityIssuerRepository>();
        services.AddScoped<EquityListingRepository>();
        services.AddScoped<EquityDailyStockPriceRepository>();
        services.AddScoped<LatestDelayedTradeRepository>();
        services.AddScoped<DelayedTradeImportPartitionRepository>();
        services.AddScoped<DelayedTradeFileCaptureRepository>();
        services.AddScoped<DelayedTradePendingVolumeRepository>();
        services.AddScoped<EquityMarketRegistrationRepository>();
        services.AddScoped<ErrorRepository>();
        services.AddScoped<ErrorManager>();
        services.AddScoped<StockSplitRepository>();
        services.AddScoped<CashDividendRepository>();
        services.AddScoped<SkippedSessionService>();
        services.AddSingleton(source);
        services.AddSingleton(Options.Create(options));
        services.AddSingleton<DelayedTradeBarWriter>();
        services.AddScoped<DelayedTradeImportService>();
        if (sink != null)
            services.AddSingleton(sink);
        return services.BuildServiceProvider();
    }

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
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(
                archive.CreateEntry(EuronextTradesFileParser.EntryName).Open()
            );
            writer.Write(csv);
        }
        var zip = stream.ToArray();
        return new DelayedTradeFile(
            EuronextDelayedTradeTerms.SourceKey,
            "LIS",
            window,
            DelayedTradeFetchOutcome.Served,
            EuronextDelayedTradeSource.FileUrl("LIS", window).ToString(),
            EuronextDelayedTradeTerms.TermsUrl,
            Convert.ToHexStringLower(SHA256.HashData(zip)),
            zip.Length,
            fetchedAtUtc,
            zip
        );
    }

    [Fact]
    public async Task GetSessionsSeenIntraday_ReturnsDistinctOldestFirstWithinBoundedWindow()
    {
        await using (var context = fixture.CreateDbContext())
        {
            var currentUrl = EuronextDelayedTradeSource
                .FileUrl("LIS", DelayedTradeWindow.CurrentSession)
                .ToString();
            var previousUrl = EuronextDelayedTradeSource
                .FileUrl("LIS", DelayedTradeWindow.PreviousSession)
                .ToString();

            DelayedTradeFileCapture Row(
                string market,
                DelayedTradeWindow window,
                DelayedTradeFetchOutcome outcome,
                DateOnly? sessionDate,
                DateTime fetchedAtUtc
            ) =>
                new()
                {
                    SourceKey = "euronext",
                    LocationCode = "LIS",
                    MarketCode = market,
                    Window = window,
                    Outcome = outcome,
                    SourceUrl =
                        window == DelayedTradeWindow.CurrentSession ? currentUrl : previousUrl,
                    TermsUrl = EuronextDelayedTradeTerms.TermsUrl,
                    Sha256 = new string('1', 64),
                    Bytes = 100,
                    Rows = 10,
                    SessionDate = sessionDate,
                    FetchedAtUtc = fetchedAtUtc,
                };

            context
                .Set<DelayedTradeFileCapture>()
                .AddRange(
                    // Too old (before fromDate 2026-12-20).
                    Row(
                        Lisbon.Code,
                        DelayedTradeWindow.CurrentSession,
                        DelayedTradeFetchOutcome.Served,
                        new DateOnly(2026, 12, 18),
                        new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc)
                    ),
                    // Duplicate sightings of 2026-12-24 and 2026-12-28 (should deduplicate, oldest first).
                    Row(
                        Lisbon.Code,
                        DelayedTradeWindow.CurrentSession,
                        DelayedTradeFetchOutcome.Served,
                        new DateOnly(2026, 12, 28),
                        new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc)
                    ),
                    Row(
                        Lisbon.Code,
                        DelayedTradeWindow.CurrentSession,
                        DelayedTradeFetchOutcome.Served,
                        new DateOnly(2026, 12, 24),
                        new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc)
                    ),
                    Row(
                        Lisbon.Code,
                        DelayedTradeWindow.CurrentSession,
                        DelayedTradeFetchOutcome.Served,
                        new DateOnly(2026, 12, 24),
                        new DateTime(2026, 12, 24, 16, 0, 0, DateTimeKind.Utc)
                    ),
                    // At beforeDate (2026-12-30): excluded because range is [fromDate, beforeDate).
                    Row(
                        Lisbon.Code,
                        DelayedTradeWindow.CurrentSession,
                        DelayedTradeFetchOutcome.Served,
                        new DateOnly(2026, 12, 30),
                        new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc)
                    ),
                    // Non-matching window, outcome, and market: all excluded.
                    Row(
                        Lisbon.Code,
                        DelayedTradeWindow.PreviousSession,
                        DelayedTradeFetchOutcome.Served,
                        new DateOnly(2026, 12, 22),
                        new DateTime(2026, 12, 23, 5, 0, 0, DateTimeKind.Utc)
                    ),
                    Row(
                        Lisbon.Code,
                        DelayedTradeWindow.CurrentSession,
                        DelayedTradeFetchOutcome.NoSession,
                        new DateOnly(2026, 12, 23),
                        new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc)
                    ),
                    Row(
                        "euronext-paris",
                        DelayedTradeWindow.CurrentSession,
                        DelayedTradeFetchOutcome.Served,
                        new DateOnly(2026, 12, 23),
                        new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc)
                    )
                );
            await context.SaveChangesAsync();
        }

        await using var readContext = fixture.CreateDbContext();
        var repo = new DelayedTradeFileCaptureRepository(readContext);

        var dates = await repo.GetSessionsSeenIntraday(
            Lisbon.Code,
            new DateOnly(2026, 12, 20),
            new DateOnly(2026, 12, 30)
        );

        dates.Should().Equal(new DateOnly(2026, 12, 24), new DateOnly(2026, 12, 28));
    }

    [Fact]
    public async Task EndToEnd_ClosingKeep_FallbackSettle_AndAuthoritativeUpgrade_AgainstPostgres()
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: "EDP",
            Name: "EDP",
            Isin: "PTEDP0AM0009",
            MarketCountryCode: "PT",
            MarketIdentifierCode: "XLIS",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m,
            Active: true
        );
        var listing = issuer.Securities.SelectMany(s => s.Listings).Single();
        listing.IdentitySourceUrl = "https://live.euronext.com/test-directory";
        var listingId = listing.Id;
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(issuer);
            seed.Set<EquityMarketRegistration>()
                .Add(new EquityMarketRegistration { Code = Lisbon.Code });
            await seed.SaveChangesAsync();
        }

        var source = new SwitchableSource();
        var options = new DelayedTradeScraperOptions
        {
            PartCacheDirectory = _cacheRoot,
            ClosingSessionRetentionDays = 10,
        };
        using var provider = BuildServices(source, options);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var worker = new DelayedTradeScraperWorker(
            scopeFactory,
            Options.Create(options),
            new ErrorReporter(scopeFactory, NullLogger<ErrorReporter>.Instance),
            NullLogger<DelayedTradeScraperWorker>.Instance
        );
        var state = new DelayedTradeMarketState();

        var day1 = new DateOnly(2026, 9, 14);
        var day2 = new DateOnly(2026, 9, 15);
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

        // Settle day1 authoritatively, then capture day2 closing snapshot.
        source.OnFetch = _ => day1Prev;
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(false, true, false, false),
            state,
            new DateTime(2026, 9, 15, 5, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        source.OnFetch = _ => day2Current;
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(true, false, false, false),
            state,
            new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        int capturesBeforeFallback;
        await using (var check = fixture.CreateDbContext())
            capturesBeforeFallback = await check.Set<DelayedTradeFileCapture>().CountAsync();

        // Day 3 at 08:00 Lisbon (07:00 UTC): PREVIOUS_TRADING_DAY still serves day1 -> fallback settles day2 from disk!
        source.OnFetch = _ =>
            day1Prev with
            {
                FetchedAtUtc = new DateTime(2026, 9, 16, 7, 0, 0, DateTimeKind.Utc),
            };
        await worker.RunMarket(
            Lisbon,
            new DelayedTradePlan(false, true, false, false),
            state,
            new DateTime(2026, 9, 16, 7, 0, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        await using (var check = fixture.CreateDbContext())
        {
            // Only the 1 PreviousSession fetch was captured; fallback disk replay recorded 0 captures.
            (await check.Set<DelayedTradeFileCapture>().CountAsync())
                .Should()
                .Be(capturesBeforeFallback + 1);
            var bars = await check
                .Set<EquityDailyStockPrice>()
                .Where(p => p.EquityListingId == listingId)
                .OrderBy(p => p.Date)
                .ToListAsync();
            bars.Select(b => (b.Date, b.Close)).Should().Equal((day1, 4.50m), (day2, 4.61m));

            var marker2 = await check
                .Set<DelayedTradeImportPartition>()
                .SingleAsync(m => m.PartitionDate == day2);
            marker2.SourceUrl.Should().Be(day2Current.SourceUrl);

            var reg = await check
                .Set<EquityMarketRegistration>()
                .SingleAsync(r => r.Code == Lisbon.Code);
            reg.DelayedTradesSessionDate.Should().Be(day2);
            reg.DelayedTradesLastError.Should().Contain("2026-09-15");
        }

        // Authoritative PreviousSession arrives with IDENTICAL SHA-256: forces Rederived and clears error!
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
            new DelayedTradePlan(false, true, false, false, LateAuthoritativeCheck: true),
            state,
            new DateTime(2026, 9, 16, 16, 10, 0, DateTimeKind.Utc),
            CancellationToken.None
        );

        await using (var check = fixture.CreateDbContext())
        {
            var marker2 = await check
                .Set<DelayedTradeImportPartition>()
                .SingleAsync(m => m.PartitionDate == day2);
            marker2.SourceUrl.Should().Be(day2Auth.SourceUrl);
            marker2.RederivedCount.Should().Be(1);

            var reg = await check
                .Set<EquityMarketRegistration>()
                .SingleAsync(r => r.Code == Lisbon.Code);
            reg.DelayedTradesSessionDate.Should().Be(day2);
            reg.DelayedTradesLastError.Should().BeNull();
        }
    }

    private sealed class MinuteSink : IDelayedTradeSessionSink
    {
        public bool IsDown { get; set; } = true;
        public Dictionary<DateOnly, decimal> Stored { get; } = [];

        public async Task Accept(
            DelayedTradeSettledSession session,
            CancellationToken cancellationToken
        )
        {
            var prints = await session.ReadPrints(cancellationToken);
            if (IsDown)
                throw new InvalidOperationException("the sink's own store is down");
            Stored[session.SessionDate] = prints.Sum(print => print.Print.Quantity);
        }
    }

    // The database refuses the closing poll's ledger row, and the sink the settled session: a restarted worker settles
    // the day from its file alone, and the next one delivers it, under the same advisory locks both times.
    [Fact]
    public async Task LostLedgerRow_ThenFailedDelivery_RecoverFromDiskAcrossRestarts_AgainstPostgres()
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: "EDP",
            Name: "EDP",
            Isin: "PTEDP0AM0009",
            MarketCountryCode: "PT",
            MarketIdentifierCode: "XLIS",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m,
            Active: true
        );
        issuer.Securities.SelectMany(s => s.Listings).Single().IdentitySourceUrl =
            "https://live.euronext.com/test-directory";
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(issuer);
            seed.Set<EquityMarketRegistration>()
                .Add(new EquityMarketRegistration { Code = Lisbon.Code });
            await seed.SaveChangesAsync();
        }
        var source = new SwitchableSource();
        var sink = new MinuteSink();
        var options = new DelayedTradeScraperOptions { PartCacheDirectory = _cacheRoot };
        using var provider = BuildServices(source, options, sink);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        // One process: a worker and a state that knows only what it seeds.
        async Task<DelayedTradeMarketState> Run(DelayedTradePlan plan, DateTime utcNow)
        {
            var worker = new DelayedTradeScraperWorker(
                scopeFactory,
                Options.Create(options),
                new ErrorReporter(scopeFactory, NullLogger<ErrorReporter>.Instance),
                NullLogger<DelayedTradeScraperWorker>.Instance
            );
            var state = new DelayedTradeMarketState();
            await worker.SeedMarketState(Lisbon, state, utcNow, CancellationToken.None);
            await worker.RunMarket(Lisbon, plan, state, utcNow, CancellationToken.None);
            return state;
        }
        async Task<DelayedTradeImportPartition> Marker()
        {
            await using var context = fixture.CreateDbContext();
            return await context
                .Set<DelayedTradeImportPartition>()
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.Dataset == DelayedTradeDataset.SettledBars);
        }

        var day = new DateOnly(2026, 9, 15);
        var close = new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc);
        source.OnFetch = window => LisbonDayFile(day, window, close);
        await using (var context = fixture.CreateDbContext())
            await context.Database.ExecuteSqlRawAsync(
                """
                CREATE FUNCTION refuse_capture() RETURNS trigger LANGUAGE plpgsql AS
                $$ BEGIN RAISE EXCEPTION 'simulated lost ledger write'; END $$;
                CREATE TRIGGER refuse_capture BEFORE INSERT ON "DelayedTradeFileCapture"
                FOR EACH ROW EXECUTE FUNCTION refuse_capture();
                """
            );
        try
        {
            await Run(new DelayedTradePlan(true, false, false, false), close);
        }
        finally
        {
            await using var context = fixture.CreateDbContext();
            await context.Database.ExecuteSqlRawAsync(
                "DROP TRIGGER refuse_capture ON \"DelayedTradeFileCapture\"; DROP FUNCTION refuse_capture();"
            );
        }
        await using (var context = fixture.CreateDbContext())
            (await context.Set<DelayedTradeFileCapture>().AnyAsync()).Should().BeFalse();

        source.OnFetch = _ => throw new HttpRequestException("down");
        var nextMorning = new DateTime(2026, 9, 16, 7, 5, 0, DateTimeKind.Utc);
        var settled = await Run(new DelayedTradePlan(false, true, false, false), nextMorning);
        settled.DeliveriesPending.Should().BeTrue();
        var marker = await Marker();
        marker.PartitionDate.Should().Be(day);
        sink.Stored.Should().BeEmpty();

        sink.IsDown = false;
        var retry = new DelayedTradePlan(false, false, false, false, RetryDeliveries: true);
        var delivered = await Run(retry, nextMorning.AddHours(1));

        delivered.DeliveriesPending.Should().BeFalse();
        sink.Stored.Should().Equal(new Dictionary<DateOnly, decimal> { [day] = 100m });
        (await Marker()).Should().BeEquivalentTo(marker, "no daily row is written again");
    }

    [Fact]
    public async Task UpdateDelayedTradesStatus_AtomicGreatest_NeverRegressesSessionDateOrCapturedAt()
    {
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Set<EquityMarketRegistration>()
                .Add(new EquityMarketRegistration { Code = Lisbon.Code });
            await seed.SaveChangesAsync();
        }

        var t1 = new DateTime(2026, 9, 16, 10, 0, 0, DateTimeKind.Utc);
        var t0 = new DateTime(2026, 9, 16, 8, 0, 0, DateTimeKind.Utc);
        var newer = new DateOnly(2026, 9, 15);
        var older = new DateOnly(2026, 9, 14);

        await using (var ctx1 = fixture.CreateDbContext())
        {
            await new EquityMarketRegistrationRepository(ctx1).UpdateDelayedTradesStatus(
                Lisbon.Code,
                capturedAt: t1,
                settledDate: newer,
                lastError: null,
                updatedAt: t1
            );
        }

        // Overlapping worker committing an older settledDate and capturedAt must NOT regress either column.
        await using (var ctx2 = fixture.CreateDbContext())
        {
            await new EquityMarketRegistrationRepository(ctx2).UpdateDelayedTradesStatus(
                Lisbon.Code,
                capturedAt: t0,
                settledDate: older,
                lastError: "stale notice",
                updatedAt: t1.AddMinutes(1)
            );
        }

        // Passing null settledDate / capturedAt also preserves existing values.
        await using (var ctx3 = fixture.CreateDbContext())
        {
            await new EquityMarketRegistrationRepository(ctx3).UpdateDelayedTradesStatus(
                Lisbon.Code,
                capturedAt: null,
                settledDate: null,
                lastError: "stale notice",
                updatedAt: t1.AddMinutes(2)
            );
        }

        await using var verify = fixture.CreateDbContext();
        var reg = await verify
            .Set<EquityMarketRegistration>()
            .SingleAsync(r => r.Code == Lisbon.Code);
        reg.DelayedTradesSessionDate.Should().Be(newer);
        reg.DelayedTradesCapturedAt.Should().Be(t1);
        reg.DelayedTradesLastError.Should().Be("stale notice");
    }

    [Fact]
    public async Task ConcurrentAuthoritativeAndFallbackSettle_AgainstPostgres_NeverLetsFallbackOverwriteAuthoritativeBars()
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: "EDP",
            Name: "EDP",
            Isin: "PTEDP0AM0009",
            MarketCountryCode: "PT",
            MarketIdentifierCode: "XLIS",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m,
            Active: true
        );
        var listing = issuer.Securities.SelectMany(s => s.Listings).Single();
        listing.IdentitySourceUrl = "https://live.euronext.com/test-directory";
        var listingId = listing.Id;
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(issuer);
            await seed.SaveChangesAsync();
        }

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

        var options = new DelayedTradeScraperOptions
        {
            PartCacheDirectory = _cacheRoot,
            ClosingSessionRetentionDays = 10,
        };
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

        using var authProvider = BuildServices(authSource, options);
        using var fallbackProvider = BuildServices(fallbackSource, options);
        var settleAt = new DateTime(2026, 9, 16, 9, 0, 0, DateTimeKind.Utc);

        var authTask = Task.Run(() =>
            authProvider
                .GetRequiredService<DelayedTradeImportService>()
                .SettleSession(Lisbon, authSource, false, settleAt, CancellationToken.None)
        );
        var fallbackTask = Task.Run(() =>
            fallbackProvider
                .GetRequiredService<DelayedTradeImportService>()
                .SettleKeptSessions(
                    Lisbon,
                    fallbackSource,
                    [session],
                    settleAt,
                    CancellationToken.None
                )
        );
        await Task.WhenAll(authTask, fallbackTask);

        await using var verify = fixture.CreateDbContext();
        var bar = await verify
            .Set<EquityDailyStockPrice>()
            .SingleAsync(p => p.EquityListingId == listingId && p.Date == session);
        bar.Close.Should().Be(4.99m);
        var marker = await verify
            .Set<DelayedTradeImportPartition>()
            .SingleAsync(m => m.PartitionDate == session);
        marker.SourceUrl.Should().Be(authoritativeFile.SourceUrl);
    }

    [Fact]
    public async Task SkippedSession_TwoOverlappingWorkers_ReportAndFillOnce_AndItsOwnFileStillSettlesIt()
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: "EDP",
            Name: "EDP",
            Isin: "PTEDP0AM0009",
            MarketCountryCode: "PT",
            MarketIdentifierCode: "XLIS",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        issuer.Securities.SelectMany(security => security.Listings).Single().IdentitySourceUrl =
            "https://live.euronext.com/test-directory";
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(issuer);
            seed.Add(new EquityMarketRegistration { Code = Lisbon.Code });
            await seed.SaveChangesAsync();
        }
        var source = new SwitchableSource();
        var options = new DelayedTradeScraperOptions
        {
            PartCacheDirectory = _cacheRoot,
            ClosingSessionRetentionDays = 10,
        };
        await using var first = BuildServices(source, options);
        await using var second = BuildServices(source, options);

        // A restarted process: its state is seeded from the database.
        async Task RunOnce(IServiceProvider provider, DelayedTradePlan plan, DateTime utcNow)
        {
            var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
            var worker = new DelayedTradeScraperWorker(
                scopeFactory,
                Options.Create(options),
                new ErrorReporter(scopeFactory, NullLogger<ErrorReporter>.Instance),
                NullLogger<DelayedTradeScraperWorker>.Instance
            );
            var state = new DelayedTradeMarketState();
            await worker.SeedMarketState(Lisbon, state, utcNow, CancellationToken.None);
            await worker.RunMarket(Lisbon, plan, state, utcNow, CancellationToken.None);
        }

        var skipped = new DateOnly(2026, 9, 15);
        var settle = new DelayedTradePlan(false, true, false, false);
        var afterClose = new DateTime(2026, 9, 15, 16, 10, 0, DateTimeKind.Utc);
        source.OnFetch = window => LisbonDayFile(skipped, window, afterClose, 4.61m);
        await RunOnce(first, new DelayedTradePlan(true, false, false, false), afterClose);
        Directory.Delete(_cacheRoot, recursive: true);

        var fresh = new DateTime(2026, 9, 17, 9, 0, 0, DateTimeKind.Utc);
        source.OnFetch = window => LisbonDayFile(new DateOnly(2026, 9, 16), window, fresh, 4.70m);
        await Task.WhenAll(
            Task.Run(() => RunOnce(first, settle, fresh)),
            Task.Run(() => RunOnce(second, settle, fresh))
        );
        await RunOnce(second, settle, fresh.AddHours(1));

        await using (var context = fixture.CreateDbContext())
        {
            var bar = await context
                .Set<EquityDailyStockPrice>()
                .SingleAsync(price => price.Date == skipped);
            (bar.Close, bar.Volume, bar.SourceTicker)
                .Should()
                .Be((4.61m, 100, "XLIS:PTEDP0AM0009"));
            var gap = await context
                .Set<DelayedTradeImportPartition>()
                .SingleAsync(row => row.Dataset == DelayedTradeDataset.SessionGap);
            (gap.PartitionDate, gap.BarsInserted, gap.BarsUnsettled).Should().Be((skipped, 1, 0));
            var error = await context.Set<Error>().SingleAsync();
            error.Context.Should().Be($"DelayedTradesGap({Lisbon.Code})");
            error.Message.Should().EndWith("can settle it.", "the report is stored whole");
            (await context.Set<EquityMarketRegistration>().SingleAsync())
                .DelayedTradesLastError.Should()
                .BeNull();
        }

        source.OnFetch = window => LisbonDayFile(skipped, window, fresh.AddHours(2), 4.65m);
        await RunOnce(first, settle, fresh.AddHours(2));

        await using (var context = fixture.CreateDbContext())
        {
            var bar = await context
                .Set<EquityDailyStockPrice>()
                .SingleAsync(price => price.Date == skipped);
            bar.Close.Should().Be(4.65m);
            (
                await context
                    .Set<DelayedTradeImportPartition>()
                    .AnyAsync(row => row.Dataset == DelayedTradeDataset.SessionGap)
            )
                .Should()
                .BeFalse();
            (await context.Set<Error>().CountAsync()).Should().Be(1);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithdrawingAProvisionalBar_WaitsForAFeedWritingTheRow_AndLeavesTheFeedsBar(
        bool feedTakesTheRow
    )
    {
        var issuer = EquityIssuerSeed.Create(
            Ticker: "EDP",
            Name: "EDP",
            Isin: "PTEDP0AM0009",
            MarketCountryCode: "PT",
            MarketIdentifierCode: "XLIS",
            IdentityState: EquityIdentityState.Verified,
            TradingCurrency: "EUR",
            QuoteUnitMultiplier: 1m
        );
        issuer.Securities.SelectMany(security => security.Listings).Single().IdentitySourceUrl =
            "https://live.euronext.com/test-directory";
        await using (var seed = fixture.CreateDbContext())
        {
            seed.Add(issuer);
            await seed.SaveChangesAsync();
        }
        await using var provider = BuildServices(
            new SwitchableSource(),
            new DelayedTradeScraperOptions { PartCacheDirectory = _cacheRoot }
        );
        var writer = provider.GetRequiredService<DelayedTradeBarWriter>();
        var session = new DateOnly(2026, 9, 15);
        DelayedTradeListingReference listing;
        await using (var scope = provider.CreateAsyncScope())
            listing = await scope
                .ServiceProvider.GetRequiredService<LatestDelayedTradeRepository>()
                .GetVerifiedListings(["XLIS"])
                .SingleAsync();
        var inserted = await writer.InsertProvisional(
            listing,
            new LatestDelayedTrade
            {
                EquityListingId = listing.EquityListingId,
                Isin = listing.Isin,
                Mic = "XLIS",
                Currency = "EUR",
                SourceKey = "euronext",
                MarketCode = Lisbon.Code,
                SessionDate = session,
                SessionOpen = 4.61m,
                SessionHigh = 4.65m,
                SessionLow = 4.6m,
                LastPrice = 4.62m,
                Volume = 100,
                SourceUrl = "https://live.euronext.com/file",
                TermsUrl = EuronextDelayedTradeTerms.TermsUrl,
            },
            session.AddDays(2),
            CancellationToken.None
        );
        inserted.Should().Be(DelayedTradeBarOutcome.Inserted);
        DelayedTradeImportPartition record;
        await using (var context = fixture.CreateDbContext())
            record = await context.Set<DelayedTradeImportPartition>().AsNoTracking().SingleAsync();

        await using var feed = fixture.CreateDbContext();
        await using var writing = await feed.Database.BeginTransactionAsync();
        if (feedTakesTheRow)
            await feed.Set<EquityDailyStockPrice>()
                .ExecuteUpdateAsync(setters =>
                    setters.SetProperty(price => price.SourceTicker, "EDP")
                );
        var withdrawal = Task.Run(() =>
            writer.ResolveProvisional(
                record,
                _ => ProvisionalBarVerdict.Absent,
                CancellationToken.None
            )
        );
        if (feedTakesTheRow)
        {
            await Task.Delay(500);
            withdrawal.IsCompleted.Should().BeFalse("the feed holds the row");
        }
        await writing.CommitAsync();

        (await withdrawal).Should().Be(!feedTakesTheRow);
        await using var after = fixture.CreateDbContext();
        (await after.Set<EquityDailyStockPrice>().Select(price => price.SourceTicker).ToListAsync())
            .Should()
            .Equal(feedTakesTheRow ? ["EDP"] : []);
        (await after.Set<DelayedTradeImportPartition>().AnyAsync()).Should().BeFalse();
    }
}
