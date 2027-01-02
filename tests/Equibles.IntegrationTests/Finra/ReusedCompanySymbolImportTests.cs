using Equibles.CommonStocks.Data.Models;
using Equibles.Core.Calendars;
using Equibles.Core.Configuration;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;
using static Equibles.IntegrationTests.Finra.CompanySymbolSeed;
using Table = Equibles.IntegrationTests.Finra.FundSymbolSeed.Table;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// What the four imports file under a symbol a closed company used before, with the setting on and off:
/// the fails row by row by their own numbers, the others around the start, and all of it again once a
/// start lifts.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReusedCompanySymbolImportTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string OtherCusip = "700000700";

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly DateOnly Today = UsMarketCalendar.EasternDate(Now);

    // Four months back, so that every file of the month is published and the weekly data still is.
    private static readonly DateOnly Month = new DateOnly(Today.Year, Today.Month, 1).AddMonths(-4);
    private static readonly DateOnly ClosedFirst = Month.AddDays(1);
    private static readonly DateOnly SharedDay = Month.AddDays(3);
    private static readonly DateOnly ClosedLast = Month.AddDays(9);
    private static readonly DateOnly StartsOn = Month.AddDays(10);
    private static readonly DateOnly FirstOwnDay = UsMarketCalendar.NextOrSameTradingDay(StartsOn);
    private static readonly DateOnly OwnFirst = Month.AddDays(14);
    private static readonly DateOnly OwnLast = Month.AddDays(20);

    private EquityListing _active;
    private EquityListing _closed;

    // The refresh and the imports must share it: a date owed since a later instant is not due yet.
    private static TimeProvider Clock()
    {
        var clock = Substitute.For<TimeProvider>();
        clock.GetUtcNow().Returns(Now);
        return clock;
    }

    private async Task Seed()
    {
        _active = ActiveCompany(DbContext);
        _closed = ClosedCompany(DbContext, ClosedFirst.AddDays(2));
        Settled(DbContext, ClosedCusip, ClosedFirst, ClosedLast);
        Settled(DbContext, UnknownCusip, SharedDay, SharedDay);
        Settled(DbContext, ActiveCusip, OwnFirst, OwnLast);
        FundSymbolSeed.ArchiveRead(DbContext);
        // The listed-record sweep has read every published file too.
        DbContext.Add(
            new BackfillState
            {
                Name = FtdImportService.ListedRecordSweepCursorName,
                Floor = FailsArchive.FrontierOf(
                    FailsArchive
                        .GetFileNames(FailsArchive.OldestFileDate)
                        .Last(file => !FailsArchive.IsRecentFile(file))
                ),
            }
        );
        await Save();
    }

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private async Task Refresh(bool acts, int times = 1)
    {
        for (var run = 0; run < times; run++)
        {
            await using var db = Fixture.CreateDbContext();
            await Service(db, acts, Clock()).Refresh(CancellationToken.None);
        }
    }

    private static WorkerOptions Worker(bool acts, DateOnly from) =>
        new()
        {
            ReconcileReusedCompanySymbols = acts,
            MinSyncDate = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        };

    private static FundImports.FailLine Line(DateOnly date, string cusip, int quantity) =>
        new(date, cusip, Ticker, quantity);

    private async Task ReadArchive(bool acts, params FundImports.FailLine[] lines)
    {
        var import = FundImports.Fails(Fixture, Worker(acts, Month), lines);
        while (await import.BackfillListedRecords(CancellationToken.None)) { }
    }

    private Task<List<(Guid Listing, string Ticker, DateOnly Date, long Figure)>> Rows(
        Table table
    ) => FundSymbolSeed.Rows(DbContext, table);

    private Task<EquityListingCompanySymbolStart> Start() =>
        DbContext.Set<EquityListingCompanySymbolStart>().AsNoTracking().SingleAsync();

    // As the import filed them by today's symbol: on the shared day the file's last record won.
    private void SeedFailsFiledBySymbol()
    {
        Row(DbContext, Table.FailToDeliver, _active.Id, ClosedFirst, 5);
        Row(DbContext, Table.FailToDeliver, _active.Id, SharedDay, 7);
        Row(DbContext, Table.FailToDeliver, _active.Id, ClosedLast, 8);
        Row(DbContext, Table.FailToDeliver, _active.Id, OwnFirst, 9);
    }

    private static FundImports.FailLine[] ArchiveLines() =>
        [
            Line(ClosedFirst, ClosedCusip, 5),
            Line(SharedDay, ClosedCusip, 6),
            Line(SharedDay, UnknownCusip, 7),
            Line(ClosedLast, ClosedCusip, 8),
            Line(OwnFirst, ActiveCusip, 9),
        ];

    [Fact]
    public async Task Fails_SettingOn_AreFiledAgainByEachRowsOwnNumber()
    {
        await Seed();
        SeedFailsFiledBySymbol();
        await Save();
        var filed = await Rows(Table.FailToDeliver);

        await Refresh(acts: true, times: 2);

        (await Rows(Table.FailToDeliver))
            .Should()
            .BeEquivalentTo(filed, "the pass leaves the fails to the archive");

        await ReadArchive(true, ArchiveLines());

        (Guid, string, DateOnly, long)[] expected =
        [
            (_closed.Id, Ticker, ClosedFirst, 5L),
            (_closed.Id, Ticker, SharedDay, 6L),
            (_closed.Id, Ticker, ClosedLast, 8L),
            // Nobody holds the number behind this row, so it is not proven to be anyone's.
            (_active.Id, Ticker, SharedDay, 7L),
            (_active.Id, Ticker, OwnFirst, 9L),
        ];
        (await Rows(Table.FailToDeliver)).Should().BeEquivalentTo(expected);
        var start = await Start();
        start.FailsSkippedFrom.Should().Be(ClosedFirst);
        start.MovedRows.Should().Be(2);

        await Refresh(acts: true, times: 2);
        (await DbContext.Set<BackfillState>().AsNoTracking().ToListAsync())
            .Should()
            .NotContain(
                state => state.Name.StartsWith(FailsArchive.SkippedTickerPrefix),
                "the archive is asked for once"
            );
        await ReadArchive(true, ArchiveLines());
        (await Rows(Table.FailToDeliver)).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public async Task Fails_SettingOff_AreFiledByTheSymbolAsBefore()
    {
        await Seed();
        await Refresh(acts: false, times: 2);
        await DbContext
            .Set<BackfillState>()
            .Where(state => state.Name == FtdImportService.ListedRecordSweepCursorName)
            .ExecuteDeleteAsync();

        await ReadArchive(false, ArchiveLines());

        (await Rows(Table.FailToDeliver))
            .Should()
            .BeEquivalentTo([
                (_active.Id, Ticker, ClosedFirst, 5L),
                (_active.Id, Ticker, SharedDay, 7L),
                (_active.Id, Ticker, ClosedLast, 8L),
                (_active.Id, Ticker, OwnFirst, 9L),
            ]);
        (await Start()).FailsSkippedFrom.Should().BeNull();
    }

    [Fact]
    public async Task Fails_AWriteFails_KeepsTheWrongRowsAndStoresNoReplacement()
    {
        await Seed();
        SeedFailsFiledBySymbol();
        await Save();
        await Refresh(acts: true, times: 2);
        var before = await Rows(Table.FailToDeliver);
        await DbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE FUNCTION refuse_test_delete() RETURNS trigger LANGUAGE plpgsql AS
                'BEGIN RAISE EXCEPTION ''interrupted''; END';
            CREATE TRIGGER refuse_test_delete BEFORE DELETE ON "FailToDeliver"
                FOR EACH ROW EXECUTE FUNCTION refuse_test_delete();
            """
        );
        try
        {
            await FluentActions
                .Awaiting(() => ReadArchive(true, ArchiveLines()))
                .Should()
                .ThrowAsync<Exception>();
        }
        finally
        {
            await DbContext.Database.ExecuteSqlRawAsync(
                "DROP FUNCTION refuse_test_delete() CASCADE"
            );
        }

        (await Rows(Table.FailToDeliver)).Should().BeEquivalentTo(before);
        (await Start()).FailsSkippedFrom.Should().BeNull();

        await ReadArchive(true, ArchiveLines());

        (await Rows(Table.FailToDeliver))
            .Where(row => row.Listing == _closed.Id)
            .Should()
            .HaveCount(3, "the sweep reads the file again");
    }

    // A third company's number can be the active company's own, held by a duplicate of it not merged yet.
    [Fact]
    public async Task Fails_AfterTheStart_OnlyTheClosedCompanysNumberIsKeptFromTheListing()
    {
        await Seed();
        DbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000980009",
                Ticker: "OTHR",
                Name: "Sample New Co, twice",
                Cusip: OtherCusip
            )
        );
        await Save();
        await Refresh(acts: true, times: 2);

        await ReadArchive(
            true,
            Line(OwnFirst, ActiveCusip, 9),
            Line(OwnFirst.AddDays(1), OtherCusip, 10),
            Line(OwnFirst.AddDays(2), UnknownCusip, 11),
            Line(OwnFirst.AddDays(3), ClosedCusip, 12)
        );

        (await Rows(Table.FailToDeliver))
            .Should()
            .BeEquivalentTo([
                (_active.Id, Ticker, OwnFirst, 9L),
                (_active.Id, Ticker, OwnFirst.AddDays(1), 10L),
                (_active.Id, Ticker, OwnFirst.AddDays(2), 11L),
                (_closed.Id, Ticker, OwnFirst.AddDays(3), 12L),
            ]);
        (await Start()).FailsSkippedFrom.Should().Be(OwnFirst.AddDays(3));
    }

    // The new company trades from the day before the closed one's last fail.
    [Fact]
    public async Task Fails_BeforeTheStart_KeepOnlyWhatIsProvenTheListingsOwn()
    {
        await Seed();
        var startsOn = ClosedLast.AddDays(-1);
        Price(DbContext, _active.Id, startsOn);
        Row(DbContext, Table.FailToDeliver, _active.Id, ClosedLast, 8);
        await Save();
        await Refresh(acts: true, times: 2);
        (await Start()).StartsOn.Should().Be(startsOn);

        await ReadArchive(
            true,
            Line(startsOn.AddDays(-2), UnknownCusip, 6),
            Line(startsOn.AddDays(-1), ActiveCusip, 7),
            Line(startsOn, UnknownCusip, 5),
            Line(ClosedLast, ClosedCusip, 8)
        );

        (await Rows(Table.FailToDeliver))
            .Should()
            .BeEquivalentTo([
                (_active.Id, Ticker, startsOn.AddDays(-1), 7L),
                (_active.Id, Ticker, startsOn, 5L),
                (_closed.Id, Ticker, ClosedLast, 8L),
            ]);
        (await Start()).FailsSkippedFrom.Should().Be(startsOn.AddDays(-2));
    }

    [Fact]
    public async Task Fails_ClosedListingHasTheDateUnderAnotherSymbol_LeavesBothRows()
    {
        await Seed();
        Row(DbContext, Table.FailToDeliver, _closed.Id, ClosedFirst, 50, "OLDC");
        Row(DbContext, Table.FailToDeliver, _active.Id, ClosedFirst, 5);
        await Save();
        await Refresh(acts: true, times: 2);

        await ReadArchive(true, Line(ClosedFirst, ClosedCusip, 5));

        (await Rows(Table.FailToDeliver))
            .Should()
            .BeEquivalentTo([
                (_closed.Id, "OLDC", ClosedFirst, 50L),
                (_active.Id, Ticker, ClosedFirst, 5L),
            ]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fails_StoredUnderAFormerSymbol_KeepTheirFiguresOnlyWithTheSettingOn(bool acts)
    {
        await Seed();
        Row(DbContext, Table.FailToDeliver, _active.Id, OwnFirst, 90, "OLDN");
        await DbContext
            .Set<BackfillState>()
            .Where(state => state.Name == FtdImportService.ListedRecordSweepCursorName)
            .ExecuteDeleteAsync();
        await Save();
        await Refresh(acts, times: 2);

        await ReadArchive(acts, Line(OwnFirst, ActiveCusip, 9));

        (await Rows(Table.FailToDeliver))
            .Should()
            .Equal((_active.Id, "OLDN", OwnFirst, acts ? 90L : 9L));
    }

    [Fact]
    public async Task Fails_SettingOn_StillDateEveryNumberUnderTheSymbol()
    {
        await Seed();
        await Refresh(acts: true, times: 2);
        await DbContext.Set<FailToDeliverCusipSpan>().ExecuteDeleteAsync();
        await DbContext
            .Set<BackfillState>()
            .Where(state => state.Name == FailsArchive.SettlementSweepCursorName)
            .ExecuteDeleteAsync();
        var import = FundImports.Fails(Fixture, Worker(true, Month), ArchiveLines());

        while (await import.BackfillListedCusipSettlementDates(CancellationToken.None)) { }

        (
            await DbContext
                .Set<FailToDeliverCusipSpan>()
                .OrderBy(span => span.Cusip)
                .Select(span => span.Cusip)
                .ToListAsync()
        )
            .Should()
            .Equal(ClosedCusip, UnknownCusip, ActiveCusip);
    }

    private async Task ImportShortVolume(bool acts, DateOnly from)
    {
        var client = Substitute.For<IFinraClient>();
        client
            .GetDailyShortVolume(Arg.Any<DateOnly>())
            .Returns([
                new ShortVolumeRecord
                {
                    Symbol = Ticker,
                    ShortVolume = 5,
                    TotalVolume = 100,
                },
            ]);
        var options = Worker(acts, from);
        var scopes = FundImports.Scopes(Fixture, options);
        await using var db = Fixture.CreateDbContext();
        await new ShortVolumeImportService(
            scopes,
            Substitute.For<ILogger<ShortVolumeImportService>>(),
            client,
            new TickerMapService(scopes, workerOptions: Options.Create(options)),
            FundImports.Errors(),
            Options.Create(options),
            Options.Create(
                new FinraScraperOptions
                {
                    ShortVolumeBackfillDatesPerCycle = 1000,
                    OwedHistoryCoalesceDays = 0,
                }
            ),
            new FinraImportPartitionTracker(new FinraImportPartitionRepository(db)),
            Clock()
        ).Import(CancellationToken.None);
    }

    private Task ImportShortInterest(bool acts, params DateOnly[] dates) =>
        FundImports.ImportShortInterest(
            Fixture,
            Worker(acts, dates.Min()),
            FundImports.ShortInterestSource(dates.ToDictionary(date => date, _ => new[] { Ticker }))
        );

    private async Task ImportOffExchangeVolume(bool acts, DateOnly from)
    {
        OffExchangeWeeklyRecord Weekly(string tier, string type, long quantity) =>
            new()
            {
                Symbol = Ticker,
                TierIdentifier = tier,
                SummaryTypeCode = type,
                TotalWeeklyShareQuantity = quantity,
                TotalWeeklyTradeCount = 1,
            };
        var client = Substitute.For<IFinraClient>();
        client
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns([
                Weekly("T1", "ATS_W_SMBL", 5),
                Weekly("T2", "OTC_W_SMBL", 0),
                Weekly("OTCE", "OTC_W_SMBL", 0),
            ]);
        var options = Worker(acts, from);
        var scopes = FundImports.Scopes(Fixture, options);
        await using var db = Fixture.CreateDbContext();
        await new OffExchangeVolumeImportService(
            scopes,
            Substitute.For<ILogger<OffExchangeVolumeImportService>>(),
            client,
            new TickerMapService(scopes, workerOptions: Options.Create(options)),
            FundImports.Errors(),
            Options.Create(options),
            new FinraImportPartitionTracker(new FinraImportPartitionRepository(db)),
            Clock()
        ).Import(CancellationToken.None);
    }

    private async Task<List<DateOnly>> Filed(Table table) =>
        (await Rows(table))
            .Where(row => row.Listing == _active.Id)
            .Select(row => row.Date)
            .Order()
            .ToList();

    private static List<DateOnly> TradingDays(DateOnly from) =>
        Enumerable
            .Range(0, Today.DayNumber - from.DayNumber + 1)
            .Select(from.AddDays)
            .Where(UsMarketCalendar.IsTradingDay)
            .ToList();

    private static DateOnly WeekStart(DateOnly date) =>
        date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinraImports_AroundTheStart_FileEarlierDatesOnlyWithTheSettingOff(bool acts)
    {
        await Seed();
        await Refresh(acts, times: 2);

        await ImportShortVolume(acts, Month);
        await ImportShortInterest(acts, ClosedLast, FirstOwnDay);
        await ImportOffExchangeVolume(acts, Month);

        (await Filed(Table.DailyShortVolume))
            .Should()
            .Equal(TradingDays(Month).Where(date => !acts || date >= StartsOn));
        (await Filed(Table.ShortInterest))
            .Should()
            .Equal(acts ? [FirstOwnDay] : [ClosedLast, FirstOwnDay]);
        (await Filed(Table.OffExchangeVolume))
            .Should()
            .StartWith(WeekStart(acts ? FirstOwnDay : Month));
    }

    // The closed company's last fail is on a Friday, so its start is a Saturday inside its last week.
    [Fact]
    public async Task OffExchangeImport_StartOnAWeekend_RefusesTheClosedCompanysLastWholeWeek()
    {
        await Seed();
        var week = WeekStart(Month.AddDays(13));
        await DbContext
            .Set<FailToDeliverCusipSpan>()
            .Where(span => span.Cusip == ClosedCusip)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.LastSettledOn, week.AddDays(4)));
        await DbContext
            .Set<FailToDeliverCusipSpan>()
            .Where(span => span.Cusip == ActiveCusip)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.FirstSettledOn, week.AddDays(7))
                    .SetProperty(row => row.LastSettledOn, week.AddDays(8))
            );
        await Refresh(acts: true, times: 2);
        (await Start()).StartsOn.Value.DayOfWeek.Should().Be(DayOfWeek.Saturday);

        await ImportOffExchangeVolume(true, Month);

        (await Filed(Table.OffExchangeVolume)).Should().StartWith(week.AddDays(7));
    }

    [Fact]
    public async Task StartLifts_EveryImportFilesTheRefusedDatesAgain()
    {
        await Seed();
        await Refresh(acts: true, times: 2);
        await ImportShortVolume(true, Month);
        await ImportShortInterest(true, ClosedLast, FirstOwnDay);
        await ImportOffExchangeVolume(true, Month);
        await ReadArchive(true, ArchiveLines());
        foreach (var table in Enum.GetValues<Table>())
            (await Filed(table)).Should().OnlyContain(date => date.AddDays(6) >= StartsOn);

        // The active company turns out to have held the number too.
        DbContext.Add(
            new EquityIssuerCusipAlias
            {
                EquityIssuerId = await DbContext
                    .Set<EquityListing>()
                    .Where(listing => listing.Id == _active.Id)
                    .Select(listing => listing.Security.EquityIssuerId)
                    .SingleAsync(),
                Cusip = ClosedCusip,
            }
        );
        await Save();
        await Refresh(acts: true);
        await ImportShortVolume(true, Month);
        await ImportShortInterest(true, ClosedLast, FirstOwnDay);
        await ImportOffExchangeVolume(true, Month);
        await ReadArchive(true, ArchiveLines());

        (await Filed(Table.DailyShortVolume)).Should().Equal(TradingDays(Month));
        (await Filed(Table.ShortInterest)).Should().Equal(ClosedLast, FirstOwnDay);
        (await Filed(Table.OffExchangeVolume)).Should().StartWith(WeekStart(Month));
        (await Filed(Table.FailToDeliver))
            .Should()
            .Equal(ClosedFirst, SharedDay, ClosedLast, OwnFirst);
    }
}
