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
/// Contract: a session seen trading never loses its closing file. The file is on disk before any reading or ledger
/// row is saved, and a session known from that file alone is settled from it; an empty, missing or older
/// current-session file ends the day's closing polls only on a day nothing traded; one refresh after the intraday
/// window takes the prints published late; and a day that ends without a whole file says so once.
/// </summary>
public class DelayedTradeClosingRetentionTests : IDisposable
{
    private static readonly EquityMarket Lisbon = EquityMarketCatalog.TryGet("euronext-lisbon");
    private static readonly DateOnly Session = RecordedLisbon.Session;
    private static readonly DateOnly SessionBefore = Session.AddDays(-1);

    // Past the next day's open, when an owed session may settle from its kept file.
    private static readonly DateTime NextMorning = RecordedLisbon.At(7, 5).AddDays(1);

    private readonly string _cacheRoot = Path.Combine(
        Path.GetTempPath(),
        $"closing-retention-test-{Guid.NewGuid():N}"
    );
    private readonly ScriptedVenue _venue = new();
    private readonly DelayedTradeDbFixture _db;
    private readonly EquityListing _line;

    public DelayedTradeClosingRetentionTests()
    {
        _db = DelayedTradeLane.Database(_venue, ScraperOptions, Lisbon);
        _line = _db.ListingOf(_db.SeedListing("PHR", "PTPTC0AM0009"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_cacheRoot))
            Directory.Delete(_cacheRoot, recursive: true);
    }

    private DelayedTradeScraperOptions ScraperOptions => new() { PartCacheDirectory = _cacheRoot };

    private DelayedTradeSessionFileStore Store => new(_cacheRoot);

    private DelayedTradeLane Start() => new(_db, ScraperOptions, Lisbon);

    private static DelayedTradeFile Current(DateTime at, DateTime? publishedBy = null) =>
        RecordedLisbon.File(DelayedTradeWindow.CurrentSession, at, publishedBy);

    private static DelayedTradeFile SessionBeforeFile(DelayedTradeWindow window, DateTime at) =>
        RecordedLisbon.File(window, at, session: SessionBefore);

    private async Task Poll(
        DelayedTradeLane lane,
        DateTime at,
        Func<DateTime, DelayedTradeFile> serve
    )
    {
        _venue.Current = () => serve(at);
        await lane.Tick(at);
    }

    private void FailSavesOf<TEntity>()
        where TEntity : class =>
        _db.BeforeSave = context =>
        {
            if (context.ChangeTracker.Entries<TEntity>().Any())
                throw new DbUpdateException("simulated lost connection");
        };

    private List<Error> Errors(string context)
    {
        using var database = _db.NewContext();
        return database.Set<Error>().Where(error => error.Context == context).ToList();
    }

    private List<DateOnly> SettledSessions()
    {
        using var database = _db.NewContext();
        return database
            .Set<DelayedTradeImportPartition>()
            .Where(row => row.Dataset == DelayedTradeDataset.SettledBars)
            .Select(row => row.PartitionDate)
            .Order()
            .ToList();
    }

    [Theory]
    [InlineData("readings", true)]
    [InlineData("readings", false)]
    [InlineData("ledger", true)]
    [InlineData("ledger", false)]
    public async Task ClosingFile_WhoseDatabaseWritesFail_StillSettlesItsSession(
        string failing,
        bool restart
    )
    {
        var lane = Start();
        if (failing == "readings")
            FailSavesOf<LatestDelayedTrade>();
        else
            FailSavesOf<DelayedTradeFileCapture>();
        await Poll(lane, RecordedLisbon.FirstClosingPoll, at => Current(at));
        _db.BeforeSave = null;
        using (var context = _db.NewContext())
            context.Set<DelayedTradeFileCapture>().Should().BeEmpty("the ledger knows nothing");

        // The venue's previous-session file never flips to the session.
        _venue.Previous = () => SessionBeforeFile(DelayedTradeWindow.PreviousSession, NextMorning);
        _venue.Current = () =>
            RecordedLisbon.Missing(DelayedTradeWindow.CurrentSession, NextMorning);
        if (restart)
            lane = Start();
        foreach (var hour in new[] { -6, 0 })
            await lane.Tick(NextMorning.AddHours(hour));

        SettledSessions().Should().Equal(SessionBefore, Session);
        _db.Prices(_line.Id).Select(bar => bar.Date).Should().Equal(SessionBefore, Session);
        lane.State.OwedSessions.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileFromBeforeTheClose_OrDamagedOnDisk_NeverSettlesASession(bool damaged)
    {
        var lane = Start();
        FailSavesOf<DelayedTradeFileCapture>();
        var at = damaged ? RecordedLisbon.FirstClosingPoll : RecordedLisbon.At(15, 35);
        await Poll(lane, at, moment => Current(moment));
        _db.BeforeSave = null;
        foreach (
            var content in Directory.Exists(_cacheRoot)
                ? Directory
                    .GetFiles(_cacheRoot, "*", SearchOption.AllDirectories)
                    .Where(path => Path.GetFileName(path).Length == 64)
                : []
        )
            File.WriteAllBytes(content, [1, 2, 3]);

        _venue.Previous = () => SessionBeforeFile(DelayedTradeWindow.PreviousSession, NextMorning);
        _venue.Current = () =>
            RecordedLisbon.Missing(DelayedTradeWindow.CurrentSession, NextMorning);
        lane = Start();
        await lane.Tick(NextMorning);

        SettledSessions().Should().Equal(SessionBefore);
        lane.State.OwedSessions.Should().BeEmpty();
    }

    private static DelayedTradeFile NothingOfTheDay(string kind, DateTime at) =>
        kind switch
        {
            "missing" => RecordedLisbon.Missing(DelayedTradeWindow.CurrentSession, at),
            "empty" => RecordedLisbon.HeaderOnly(DelayedTradeWindow.CurrentSession, at),
            "older session" => SessionBeforeFile(DelayedTradeWindow.CurrentSession, at),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

    [Theory]
    [InlineData("missing", true)]
    [InlineData("missing", false)]
    [InlineData("empty", true)]
    [InlineData("empty", false)]
    [InlineData("older session", true)]
    [InlineData("older session", false)]
    public async Task ClosingPoll_NothingServedOnADayThatTraded_IsAskedAgain(
        string kind,
        bool restart
    )
    {
        var lane = Start();
        await Poll(lane, RecordedLisbon.At(12, 0), at => Current(at, at));
        await Poll(lane, RecordedLisbon.FirstClosingPoll, at => NothingOfTheDay(kind, at));
        await Poll(lane, RecordedLisbon.AfterTheWindow, at => NothingOfTheDay(kind, at));
        Store.Read(Lisbon.Code, Session).Should().BeNull();

        if (restart)
            lane = Start();
        await Poll(lane, RecordedLisbon.At(18, 0), at => NothingOfTheDay(kind, at));
        await Poll(lane, RecordedLisbon.At(18, 15), at => Current(at));

        Store.Read(Lisbon.Code, Session).IsWhole.Should().BeTrue();
        _venue.Fetches.Clear();
        await lane.Tick(RecordedLisbon.At(18, 30));
        _venue.Fetches.Should().BeEmpty("the day's whole file is kept");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("older session")]
    public async Task ClosingPoll_NothingServedOnAHoliday_EndsTheDay(string kind)
    {
        var lane = Start();
        await Poll(lane, RecordedLisbon.At(12, 0), at => NothingOfTheDay(kind, at));
        await Poll(lane, RecordedLisbon.FirstClosingPoll, at => NothingOfTheDay(kind, at));

        _venue.Fetches.Clear();
        foreach (var hour in new[] { 16, 18, 20, 22 })
            await lane.Tick(RecordedLisbon.At(hour, 50));

        _venue.Fetches.Should().NotContain(DelayedTradeWindow.CurrentSession);
        Errors($"DelayedTradesClose({Lisbon.Code})").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinalRefresh_TakesThePrintsPublishedAfterTheFirstWholeFile(bool restart)
    {
        var lane = Start();
        await Poll(
            lane,
            RecordedLisbon.FirstClosingPoll,
            at => Current(at, RecordedLisbon.BeforeTheAuctionPrints)
        );
        var first = Store.Read(Lisbon.Code, Session);
        first.IsWhole.Should().BeTrue();

        if (restart)
            lane = Start();
        await Poll(lane, RecordedLisbon.AfterTheWindow, at => Current(at));

        var refreshed = Store.Read(Lisbon.Code, Session);
        refreshed.File.Bytes.Should().BeGreaterThan(first.File.Bytes);
        refreshed.File.FetchedAtUtc.Should().Be(RecordedLisbon.AfterTheWindow);
        _venue.Fetches.Clear();
        await lane.Tick(RecordedLisbon.At(17, 0));
        await Start().Tick(RecordedLisbon.At(17, 30));
        _venue
            .Fetches.Should()
            .NotContain(DelayedTradeWindow.CurrentSession, "one refresh is enough");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("older session")]
    [InlineData("older copy")]
    [InlineData("down")]
    public async Task FinalRefresh_ThatBringsNothingNewer_KeepsTheFirstFile_AndStops(string kind)
    {
        var lane = Start();
        await Poll(lane, RecordedLisbon.FirstClosingPoll, at => Current(at));
        var kept = Store.Read(Lisbon.Code, Session).File.SessionSha256;
        _venue.Fetches.Clear();

        for (
            var at = RecordedLisbon.AfterTheWindow;
            at < RecordedLisbon.At(22, 59);
            at = at.AddMinutes(15)
        )
            await Poll(
                lane,
                at,
                moment =>
                    kind switch
                    {
                        "older copy" => Current(moment, RecordedLisbon.BeforeTheAuctionPrints),
                        "down" => throw new HttpRequestException("503 Service Unavailable"),
                        _ => NothingOfTheDay(kind, moment),
                    }
            );

        Store.Read(Lisbon.Code, Session).File.SessionSha256.Should().Be(kept);
        _venue
            .Fetches.Count(window => window == DelayedTradeWindow.CurrentSession)
            .Should()
            .BeInRange(1, 4, "a whole file is already kept");
        Errors($"DelayedTradesClose({Lisbon.Code})").Should().BeEmpty();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("down")]
    public async Task DayThatTraded_EndingWithoutAWholeFile_IsReportedOnceThatDay(string kind)
    {
        var lane = Start();
        await Poll(lane, RecordedLisbon.At(12, 0), at => Current(at, at));
        DelayedTradeFile Serve(DateTime at) =>
            kind == "down"
                ? throw new HttpRequestException("503 Service Unavailable")
                : NothingOfTheDay(kind, at);

        // 22:59 UTC is the last minute of the Lisbon day.
        for (
            var at = RecordedLisbon.At(15, 52);
            at < RecordedLisbon.At(22, 40);
            at = at.AddMinutes(15)
        )
            await Poll(lane, at, Serve);
        Errors($"DelayedTradesClose({Lisbon.Code})").Should().BeEmpty("the day can still bring it");
        for (
            var at = RecordedLisbon.At(22, 45);
            at <= RecordedLisbon.At(22, 59);
            at = at.AddMinutes(1)
        )
            await Poll(lane, at, Serve);

        var report = Errors($"DelayedTradesClose({Lisbon.Code})").Should().ContainSingle().Subject;
        report.Message.Should().Contain("2026-09-15");

        _venue.Fetches.Clear();
        _venue.Previous = () =>
            RecordedLisbon.Missing(DelayedTradeWindow.PreviousSession, NextMorning);
        for (
            var at = RecordedLisbon.At(23, 1);
            at < RecordedLisbon.At(6, 50).AddDays(1);
            at = at.AddMinutes(30)
        )
            await Poll(lane, at, Serve);
        _venue.Fetches.Should().NotContain(DelayedTradeWindow.CurrentSession, "the day is over");
        Errors($"DelayedTradesClose({Lisbon.Code})").Should().ContainSingle();
    }
}
