using System.Net;
using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.DelayedTrades.BusinessLogic.Bars;
using Equibles.DelayedTrades.BusinessLogic.Configuration;
using Equibles.DelayedTrades.BusinessLogic.Import;
using Equibles.DelayedTrades.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Integrations.DelayedTrades;
using Equibles.Integrations.Euronext.DelayedTrades;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.DelayedTrades;

/// <summary>
/// Contract: Euronext's funds file is a companion of the equities file, never its condition. A funds file that
/// fails, cannot be parsed, holds another session, or answers missing after the venue served it for the session
/// leaves the session partial: the shares are quoted, settled and marked, nothing the funds file printed is
/// withdrawn, the marker counts the unread file and the session's sinks are told it is partial, and the next
/// settle that reads the file derives the session again. Only the equities file dates the session.
/// </summary>
public class DelayedTradeImportCompanionTests : IDisposable
{
    private static readonly EquityMarket Amsterdam = EquityMarketCatalog.TryGet(
        "euronext-amsterdam"
    );
    private static readonly EquityMarket Milan = EquityMarketCatalog.TryGet("euronext-milan");
    private static readonly DateOnly Session = new(2026, 12, 8);
    private static readonly DateTime AfterClose = new(2026, 12, 8, 17, 30, 0, DateTimeKind.Utc);

    // Each test's own: what a settle keeps for its sinks is found again by the next settle of the same session.
    private readonly string _cacheRoot = Path.Combine(
        Path.GetTempPath(),
        $"import-companion-test-{Guid.NewGuid():N}"
    );

    public void Dispose()
    {
        if (Directory.Exists(_cacheRoot))
            Directory.Delete(_cacheRoot, recursive: true);
    }

    // Answers each fetch with the file the test sets, so one service reads a session several times.
    private sealed class SettableSource : IDelayedTradeSource
    {
        private readonly EuronextDelayedTradeSource _inner = new(new HttpClient());
        public DelayedTradeFile File { get; set; }
        public int Parses { get; private set; }
        public string SourceKey => EuronextDelayedTradeTerms.SourceKey;
        public DelayedTradeAttribution Attribution => EuronextDelayedTradeTerms.Attribution;

        public Task<DelayedTradeFile> Fetch(
            string locationCode,
            DelayedTradeWindow window,
            CancellationToken cancellationToken
        ) => Task.FromResult(File);

        public IEnumerable<DelayedTradePrint> Parse(
            DelayedTradeFile served,
            DelayedTradeParseCounters counters
        )
        {
            Parses++;
            return _inner.Parse(served, counters);
        }
    }

    private sealed class RecordingSink : IDelayedTradeSessionSink
    {
        public List<(
            DelayedTradeSettleOutcome Outcome,
            bool Whole,
            List<string> Tickers
        )> Offers { get; } = [];

        public async Task Accept(
            DelayedTradeSettledSession session,
            CancellationToken cancellationToken
        )
        {
            var prints = await session.ReadPrints(cancellationToken);
            Offers.Add(
                (
                    session.Outcome,
                    session.IsWhole,
                    prints.Select(print => print.Listing.Ticker).Distinct().Order().ToList()
                )
            );
        }
    }

    private sealed record AmsterdamLines(
        EquityIssuer Share,
        EquityIssuer Note,
        EquityIssuer EuroFund,
        EquityIssuer DollarFund
    );

    private static AmsterdamLines SeedAmsterdam(DelayedTradeDbFixture db) =>
        new(
            db.SeedListing("HYDRA", "NL0009391242", mic: "XAMS", country: "NL"),
            db.SeedListing("VBTC", "DE000A28M8D0", mic: "XAMC", country: "NL", currency: "USD"),
            db.SeedListing("NAQS", "IE0001ZFMLN7", mic: "XAMS", country: "NL"),
            db.SeedListing("NASQ", "IE0001ZFMLN7", mic: "XAMC", country: "NL", currency: "USD")
        );

    private DelayedTradeImportService Service(DelayedTradeDbFixture db) =>
        new(
            db.ScopeFactory,
            new DelayedTradeBarWriter(db.ScopeFactory, NullLogger<DelayedTradeBarWriter>.Instance),
            Microsoft.Extensions.Options.Options.Create(
                new DelayedTradeScraperOptions { PartCacheDirectory = _cacheRoot }
            ),
            NullLogger<DelayedTradeImportService>.Instance
        );

    private static DelayedTradeFile AmsterdamEquities(
        DelayedTradeWindow window = DelayedTradeWindow.PreviousSession,
        DateTime? fetchedAt = null
    ) =>
        TradesFixture.Served(
            TradesFixture.Zip(TradesFixture.Csv(TradesFixture.AmsterdamEquitiesExcerpt)),
            window,
            fetchedAt ?? TradesFixture.AmsterdamFetchedAt,
            "AMS"
        );

    private static DelayedTradeFile AmsterdamWith(
        Func<DelayedTradeFile, DelayedTradeFile> funds,
        DelayedTradeWindow window = DelayedTradeWindow.PreviousSession,
        DateTime? fetchedAt = null
    ) => TradesFixture.WithFunds(AmsterdamEquities(window, fetchedAt), funds);

    private static Func<DelayedTradeFile, DelayedTradeFile> Refused() =>
        TradesFixture.FundsFailing(
            new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden)
        );

    // The ways a funds file reaches the import unreadable: refused by the venue, a challenge page served in its place,
    // a zip whose entry was renamed, and a file with more malformed rows than the parser accepts.
    private static Func<DelayedTradeFile, DelayedTradeFile> Unreadable(string kind)
    {
        var real = TradesFixture.Csv(TradesFixture.AmsterdamFundsExcerpt);
        return kind switch
        {
            "refused" => Refused(),
            "challenge page" => TradesFixture.FundsServing(
                Encoding.UTF8.GetBytes("<html><body>Checking your browser</body></html>")
            ),
            "renamed entry" => TradesFixture.Funds(
                TradesFixture.AmsterdamFundsExcerpt,
                entryName: "Trades_ETFs.csv"
            ),
            "malformed rows" => TradesFixture.FundsServing(
                TradesFixture.Zip(
                    string.Join('\n', real.Split('\n').Take(2))
                        + "\n"
                        + string.Concat(
                            Enumerable.Repeat(
                                "\"2026-12-08T09:00:00Z\",\"-\",\"-\"\n",
                                EuronextTradesFileParser.MaxMalformedRows + 1
                            )
                        ),
                    EuronextTradesFileParser.FundsEntryName
                )
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static DelayedTradeFileCapture FundsCapture(
        DelayedTradeDbFixture db,
        DelayedTradeFile file
    )
    {
        using var context = db.NewContext();
        return context
            .Set<DelayedTradeFileCapture>()
            .Where(capture => capture.SourceUrl == file.Companions[0].SourceUrl)
            .AsEnumerable()
            .OrderBy(capture => capture.FetchedAtUtc)
            .ThenBy(capture => capture.Id)
            .Last();
    }

    private static DelayedTradeImportPartition Marker(DelayedTradeDbFixture db)
    {
        using var context = db.NewContext();
        return context.Set<DelayedTradeImportPartition>().Single();
    }

    private static Dictionary<Guid, LatestDelayedTrade> Readings(DelayedTradeDbFixture db)
    {
        using var context = db.NewContext();
        return context.Set<LatestDelayedTrade>().ToDictionary(row => row.EquityListingId);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("challenge page")]
    [InlineData("renamed entry")]
    [InlineData("malformed rows")]
    public async Task Settle_AFundsFileThatCannotBeRead_SettlesAndMarksTheShares(string kind)
    {
        var sink = new RecordingSink();
        var db = new DelayedTradeDbFixture(services =>
            services.AddSingleton<IDelayedTradeSessionSink>(sink)
        );
        var lines = SeedAmsterdam(db);
        var file = AmsterdamWith(Unreadable(kind));

        var result = await Service(db)
            .SettleSession(
                Amsterdam,
                new SettableSource { File = file },
                rederive: false,
                TradesFixture.AmsterdamFetchedAt,
                CancellationToken.None
            );

        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        result.SessionDate.Should().Be(Session);
        result.IsWhole.Should().BeFalse();
        var unread = result.UnreadFiles.Should().ContainSingle().Subject;
        unread.SourceUrl.Should().Be(file.Companions[0].SourceUrl);
        unread.Failure.Should().NotBeNull();
        var share = db.Prices(db.ListingOf(lines.Share).Id).Single();
        (share.Close, share.Volume).Should().Be((191m, 93L));
        db.Prices(db.ListingOf(lines.Note).Id).Should().BeEmpty();
        var marker = Marker(db);
        marker.PartitionDate.Should().Be(Session);
        marker.UnreadFileCount.Should().Be(1);
        marker.MatchedCount.Should().Be(1);
        var capture = FundsCapture(db, file);
        capture.Outcome.Should().Be(DelayedTradeFetchOutcome.Unreadable);
        capture.SessionDate.Should().Be(Session);
        sink.Offers.Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                (DelayedTradeSettleOutcome.Imported, false, new List<string> { "HYDRA" })
            );
    }

    [Fact]
    public async Task Settle_TheFundsFileReadingOnTheNextSettle_DerivesTheSessionWhole_WithTheSharesUntouched()
    {
        var sink = new RecordingSink();
        var db = new DelayedTradeDbFixture(services =>
            services.AddSingleton<IDelayedTradeSessionSink>(sink)
        );
        var lines = SeedAmsterdam(db);
        var service = Service(db);
        var source = new SettableSource { File = AmsterdamWith(Refused()) };
        await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt,
            CancellationToken.None
        );

        source.File = TradesFixture.Amsterdam();
        var result = await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt.AddHours(1),
            CancellationToken.None
        );

        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Rederived);
        result.IsWhole.Should().BeTrue();
        var marker = Marker(db);
        marker.UnreadFileCount.Should().Be(0);
        marker.RederivedCount.Should().Be(1);
        marker.MatchedCount.Should().Be(4);
        var share = db.Prices(db.ListingOf(lines.Share).Id).Should().ContainSingle().Subject;
        (share.Close, share.Volume).Should().Be((191m, 93L));
        var note = db.Prices(db.ListingOf(lines.Note).Id).Should().ContainSingle().Subject;
        (note.Close, note.Volume).Should().Be((24.928m, 9_409L));
        db.Prices(db.ListingOf(lines.EuroFund).Id).Should().ContainSingle();
        db.Prices(db.ListingOf(lines.DollarFund).Id).Should().ContainSingle();
        sink.Offers.Select(offer => (offer.Outcome, offer.Whole))
            .Should()
            .Equal(
                (DelayedTradeSettleOutcome.Imported, false),
                (DelayedTradeSettleOutcome.Rederived, true)
            );
        sink.Offers[1].Tickers.Should().Equal("HYDRA", "NAQS", "NASQ", "VBTC");

        // Read whole, the same files again are nothing new.
        var again = await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt.AddHours(2),
            CancellationToken.None
        );
        again.Outcome.Should().Be(DelayedTradeSettleOutcome.AlreadyImported);
        again.IsWhole.Should().BeTrue();
    }

    [Fact]
    public async Task Settle_TheSameFailureAgain_ParsesNothing_OffersNothing_AndStaysPartial()
    {
        var sink = new RecordingSink();
        var db = new DelayedTradeDbFixture(services =>
            services.AddSingleton<IDelayedTradeSessionSink>(sink)
        );
        SeedAmsterdam(db);
        var service = Service(db);
        var source = new SettableSource { File = AmsterdamWith(Refused()) };
        await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt,
            CancellationToken.None
        );
        var parses = source.Parses;

        var again = await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt.AddHours(1),
            CancellationToken.None
        );

        again.Outcome.Should().Be(DelayedTradeSettleOutcome.AlreadyImported);
        again.IsWhole.Should().BeFalse();
        again.UnreadFiles.Should().ContainSingle().Which.Failure.Should().NotBeNull();
        source.Parses.Should().Be(parses);
        sink.Offers.Should().ContainSingle();
        Marker(db).UnreadFileCount.Should().Be(1);
    }

    [Fact]
    public async Task Settle_AFundsFileThatFailedAndNowAnswersMissing_NeverServedForTheSession_IsWhole()
    {
        var sink = new RecordingSink();
        var db = new DelayedTradeDbFixture(services =>
            services.AddSingleton<IDelayedTradeSessionSink>(sink)
        );
        SeedAmsterdam(db);
        var service = Service(db);
        var source = new SettableSource { File = AmsterdamWith(Refused()) };
        await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt,
            CancellationToken.None
        );

        source.File = AmsterdamWith(TradesFixture.FundsNotServed());
        var result = await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt.AddHours(1),
            CancellationToken.None
        );

        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Rederived);
        result.IsWhole.Should().BeTrue();
        Marker(db).UnreadFileCount.Should().Be(0);
        sink.Offers.Last().Whole.Should().BeTrue();
    }

    [Fact]
    public async Task Recheck_AFundsFileAnsweringMissingAfterItWasServed_KeepsTheFundBars_AndTellsTheSinksItIsPartial()
    {
        var sink = new RecordingSink();
        var db = new DelayedTradeDbFixture(services =>
            services.AddSingleton<IDelayedTradeSessionSink>(sink)
        );
        var lines = SeedAmsterdam(db);
        var service = Service(db);
        var source = new SettableSource { File = TradesFixture.Amsterdam() };
        await service.SettleSession(
            Amsterdam,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt,
            CancellationToken.None
        );

        var missing = AmsterdamWith(
            TradesFixture.FundsNotServed(),
            fetchedAt: TradesFixture.AmsterdamFetchedAt.AddHours(5)
        );
        source.File = missing;
        var result = await service.SettleSession(
            Amsterdam,
            source,
            rederive: true,
            TradesFixture.AmsterdamFetchedAt.AddHours(5),
            CancellationToken.None
        );

        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Rederived);
        result.IsWhole.Should().BeFalse();
        result
            .UnreadFiles.Should()
            .ContainSingle()
            .Which.Failure.Should()
            .BeOfType<InvalidDataException>();
        Marker(db).UnreadFileCount.Should().Be(1);
        db.Prices(db.ListingOf(lines.Note).Id).Should().ContainSingle();
        db.Prices(db.ListingOf(lines.EuroFund).Id).Should().ContainSingle();
        FundsCapture(db, missing).Outcome.Should().Be(DelayedTradeFetchOutcome.Unreadable);
        sink.Offers.Last()
            .Should()
            .BeEquivalentTo(
                (DelayedTradeSettleOutcome.Rederived, false, new List<string> { "HYDRA" })
            );
    }

    [Fact]
    public async Task Intraday_AFundsFileThatFails_QuotesTheShares_AndKeepsTheFundReadings()
    {
        var db = new DelayedTradeDbFixture();
        var lines = SeedAmsterdam(db);
        var service = Service(db);
        var source = new SettableSource
        {
            File = TradesFixture.Amsterdam(DelayedTradeWindow.CurrentSession, AfterClose),
        };
        await service.PollIntraday(Amsterdam, source, AfterClose, CancellationToken.None);
        var before = Readings(db);

        source.File = AmsterdamWith(
            Refused(),
            DelayedTradeWindow.CurrentSession,
            AfterClose.AddMinutes(15)
        );
        var result = await service.PollIntraday(
            Amsterdam,
            source,
            AfterClose.AddMinutes(15),
            CancellationToken.None
        );

        result.Outcome.Should().Be(DelayedTradeIntradayOutcome.Updated);
        result.SessionDate.Should().Be(Session);
        result.UnreadFiles.Should().ContainSingle().Which.Failure.Should().NotBeNull();
        var after = Readings(db);
        after.Keys.Should().BeEquivalentTo(before.Keys, "no fund or note reading is withdrawn");
        after[db.ListingOf(lines.Share).Id].CapturedAtUtc.Should().Be(AfterClose.AddMinutes(15));
        var note = after[db.ListingOf(lines.Note).Id];
        note.LastPrice.Should().Be(24.928m);
        note.CapturedAtUtc.Should().Be(AfterClose, "the funds file was not read again");
    }

    [Fact]
    public async Task Intraday_AFundsFileAnsweringMissingAfterItWasServed_WithdrawsNothing()
    {
        var db = new DelayedTradeDbFixture();
        SeedAmsterdam(db);
        var service = Service(db);
        var source = new SettableSource
        {
            File = AmsterdamWith(
                TradesFixture.FundsNotServed(),
                DelayedTradeWindow.CurrentSession,
                AfterClose.AddMinutes(-60)
            ),
        };
        // Before any fund traded, a missing funds file is the venue's empty file, not a failure.
        (
            await service.PollIntraday(
                Amsterdam,
                source,
                AfterClose.AddMinutes(-60),
                CancellationToken.None
            )
        )
            .UnreadFiles.Should()
            .BeEmpty();
        source.File = TradesFixture.Amsterdam(DelayedTradeWindow.CurrentSession, AfterClose);
        await service.PollIntraday(Amsterdam, source, AfterClose, CancellationToken.None);

        var missing = AmsterdamWith(
            TradesFixture.FundsNotServed(),
            DelayedTradeWindow.CurrentSession,
            AfterClose.AddMinutes(15)
        );
        source.File = missing;
        var result = await service.PollIntraday(
            Amsterdam,
            source,
            AfterClose.AddMinutes(15),
            CancellationToken.None
        );

        Readings(db).Should().HaveCount(4);
        result
            .UnreadFiles.Should()
            .ContainSingle()
            .Which.Failure.Should()
            .BeOfType<InvalidDataException>();
        FundsCapture(db, missing).Outcome.Should().Be(DelayedTradeFetchOutcome.Unreadable);
    }

    // The venue flips its two current-session files at different moments: on 2026-12-09 the equities file holds the
    // day's first prints of the share while the funds file still holds every print of 2026-12-08.
    [Fact]
    public async Task Intraday_TheEquitiesFileDatesTheSession_NotAFundsFileStillHoldingTheLastOne()
    {
        var db = new DelayedTradeDbFixture();
        var lines = SeedAmsterdam(db);
        var service = Service(db);
        var source = new SettableSource
        {
            File = TradesFixture.Amsterdam(DelayedTradeWindow.CurrentSession, AfterClose),
        };
        await service.PollIntraday(Amsterdam, source, AfterClose, CancellationToken.None);

        var nextDay = new DateTime(2026, 12, 9, 16, 31, 25, DateTimeKind.Utc);
        var file = TradesFixture.WithFunds(
            TradesFixture.Served(
                TradesFixture.Zip(TradesFixture.Csv(TradesFixture.AmsterdamCurrentEquitiesExcerpt)),
                DelayedTradeWindow.CurrentSession,
                nextDay,
                "AMS"
            ),
            TradesFixture.Funds(TradesFixture.AmsterdamFundsExcerpt)
        );
        source.File = file;
        var result = await service.PollIntraday(Amsterdam, source, nextDay, CancellationToken.None);

        result.SessionDate.Should().Be(new DateOnly(2026, 12, 9));
        result
            .UnreadFiles.Should()
            .ContainSingle()
            .Which.Failure.Should()
            .BeNull("a file holding another session is waited for, not a failure");
        var readings = Readings(db);
        readings.Should().HaveCount(4);
        var share = readings[db.ListingOf(lines.Share).Id];
        share.SessionDate.Should().Be(new DateOnly(2026, 12, 9));
        (share.LastPrice, share.Volume).Should().Be((192m, 25L));
        readings[db.ListingOf(lines.Note).Id].SessionDate.Should().Be(Session);
        FundsCapture(db, file).SessionDate.Should().Be(Session);
    }

    [Fact]
    public async Task Settle_TheEquitiesFileDatesTheSession_AndAFundsFileOfAnotherSessionLeavesItPartial()
    {
        var db = new DelayedTradeDbFixture();
        var lines = SeedAmsterdam(db);
        var morning = new DateTime(2026, 12, 10, 5, 0, 0, DateTimeKind.Utc);
        var file = TradesFixture.WithFunds(
            TradesFixture.Served(
                TradesFixture.Zip(TradesFixture.Csv(TradesFixture.AmsterdamCurrentEquitiesExcerpt)),
                DelayedTradeWindow.PreviousSession,
                morning,
                "AMS"
            ),
            TradesFixture.Funds(TradesFixture.AmsterdamFundsExcerpt)
        );

        var result = await Service(db)
            .SettleSession(
                Amsterdam,
                new SettableSource { File = file },
                rederive: false,
                morning,
                CancellationToken.None
            );

        result.SessionDate.Should().Be(new DateOnly(2026, 12, 9));
        result.IsWhole.Should().BeFalse();
        var share = db.Prices(db.ListingOf(lines.Share).Id).Single();
        (share.Date, share.Close, share.Volume).Should().Be((new DateOnly(2026, 12, 9), 192m, 25L));
        db.Prices(db.ListingOf(lines.Note).Id).Should().BeEmpty();
        var marker = Marker(db);
        marker.UnreadFileCount.Should().Be(1);
        marker.OutOfSessionCount.Should().BeGreaterThan(0);
    }

    private static DelayedTradeFile MilanFiles(Func<DelayedTradeFile, DelayedTradeFile> funds) =>
        TradesFixture.WithFunds(
            TradesFixture.Served(
                TradesFixture.Zip(TradesFixture.Csv(TradesFixture.MilanEquitiesExcerpt)),
                DelayedTradeWindow.PreviousSession,
                TradesFixture.AmsterdamFetchedAt,
                "MIL"
            ),
            funds
        );

    // Milan's funds file of 2026-12-08 prints its funds on ETFplus (ETFP) and two off-book trades on ATFX, a venue
    // code the catalog does not store.
    [Fact]
    public async Task Settle_Milan_BarsAnEtfplusFundOnItsLine_AndIgnoresAVenueTheCatalogDoesNotHold()
    {
        var sink = new RecordingSink();
        var db = new DelayedTradeDbFixture(services =>
            services.AddSingleton<IDelayedTradeSessionSink>(sink)
        );
        var share = db.SeedListing("SHR", "IT0003865588", mic: "MTAA", country: "IT");
        var fund = db.SeedListing("FND", "IE00B4613386", mic: "ETFP", country: "IT");
        var otherVenue = db.SeedListing("ATF", "IT0005091233", mic: "ETFP", country: "IT");

        var result = await Service(db)
            .SettleSession(
                Milan,
                new SettableSource
                {
                    File = MilanFiles(TradesFixture.Funds(TradesFixture.MilanFundsExcerpt)),
                },
                rederive: false,
                TradesFixture.AmsterdamFetchedAt,
                CancellationToken.None
            );

        result.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        result.SessionDate.Should().Be(Session);
        result.IsWhole.Should().BeTrue();
        var fundBar = db.Prices(db.ListingOf(fund).Id).Single();
        (fundBar.Open, fundBar.High, fundBar.Low, fundBar.Close)
            .Should()
            .Be((51.36m, 51.42m, 51.21m, 51.21m));
        fundBar.Volume.Should().Be(432L);
        fundBar.SourceTicker.Should().Be("ETFP:IE00B4613386");
        var shareBar = db.Prices(db.ListingOf(share).Id).Single();
        (shareBar.Open, shareBar.High, shareBar.Low, shareBar.Close)
            .Should()
            .Be((8.42m, 8.48m, 8.42m, 8.48m));
        shareBar.Volume.Should().Be(517L);
        shareBar.SourceTicker.Should().Be("MTAA:IT0003865588");
        db.Prices(db.ListingOf(otherVenue).Id).Should().BeEmpty();
        result.Partition.MatchedCount.Should().Be(2);
        result.Partition.UnmatchedCount.Should().Be(2, "the two ATFX keys");
        sink.Offers.Should().ContainSingle().Which.Tickers.Should().Equal("FND", "SHR");
    }

    // The source as deployed: a refused funds file comes back unread at once, and one answering 500 is cut at the
    // budget; either way Milan's share is settled and quoted from the equities file.
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task AFundsFileAnswering403Or500_StillSettlesAndQuotesTheShares(
        HttpStatusCode status
    )
    {
        var db = new DelayedTradeDbFixture();
        var share = db.SeedListing("SHR", "IT0003865588", mic: "MTAA", country: "IT");
        var fund = db.SeedListing("FND", "IE00B4613386", mic: "ETFP", country: "IT");
        var equities = TradesFixture.Zip(TradesFixture.Csv(TradesFixture.MilanEquitiesExcerpt));
        var handler = new DelayedTradeTestHandler([
            (HttpStatusCode.OK, equities, null),
            (status, [], null),
            (HttpStatusCode.OK, equities, null),
            (status, [], null),
        ]);
        var source = new EuronextDelayedTradeSource(new HttpClient(handler))
        {
            CompanionFetchBudget = TimeSpan.FromMilliseconds(500),
        };
        var service = Service(db);

        var settled = await service.SettleSession(
            Milan,
            source,
            rederive: false,
            TradesFixture.AmsterdamFetchedAt,
            CancellationToken.None
        );
        var quoted = await service.PollIntraday(Milan, source, AfterClose, CancellationToken.None);

        settled.Outcome.Should().Be(DelayedTradeSettleOutcome.Imported);
        settled.IsWhole.Should().BeFalse();
        db.Prices(db.ListingOf(share).Id).Should().ContainSingle().Which.Close.Should().Be(8.48m);
        db.Prices(db.ListingOf(fund).Id).Should().BeEmpty();
        quoted.Outcome.Should().Be(DelayedTradeIntradayOutcome.Updated);
        quoted.UnreadFiles.Should().ContainSingle();
        Readings(db).Should().ContainKey(db.ListingOf(share).Id).And.HaveCount(1);
    }
}
