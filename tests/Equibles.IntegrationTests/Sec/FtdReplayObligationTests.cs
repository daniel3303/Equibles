using System.Net;
using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.Data.Models;
using Equibles.IntegrationTests.Finra;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Equibles.IntegrationTests.Finra.FundSymbolSeed;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// The archive replay's place and the files it owes are written by the sweep and by the fund pass at
/// once: an earlier file one of them asks for is read whatever the other writes meanwhile. And a row a
/// replay meets under another symbol keeps its own figures.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FtdReplayObligationTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Marker = "Ftd.SkippedTicker:" + Ticker;
    private const string OwnCusip = "555555550";
    private static readonly DateOnly OwedFirst = new(2023, 3, 1);
    private static readonly DateOnly OwedEarlier = new(2020, 1, 1);
    private readonly List<string> _downloaded = [];

    private static DateTime Floor(DateOnly date) =>
        FailsArchive.FrontierOf(FundImports.FailsFile(date));

    private async Task SetState(string name, DateTime? floor)
    {
        await using var db = Fixture.CreateDbContext();
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO "BackfillState" ("Name", "Floor") VALUES ({name}, {floor}::timestamptz)
            ON CONFLICT ("Name") DO UPDATE SET "Floor" = EXCLUDED."Floor"
            """
        );
    }

    // As the fund pass asks for an earlier file.
    private async Task Owe(DateOnly date)
    {
        await using var db = Fixture.CreateDbContext();
        await new BackfillStateRepository(db).LowerFloor(
            Marker,
            Floor(date),
            CancellationToken.None
        );
    }

    private Task<List<DateTime?>> Stored(string name) =>
        DbContext
            .Set<BackfillState>()
            .AsNoTracking()
            .Where(state => state.Name == name)
            .Select(state => state.Floor)
            .ToListAsync();

    private FtdImportService Import(
        IReadOnlyCollection<FundImports.FailLine> lines = null,
        Func<string, Task> onDownload = null,
        FundImports.BeforeCommand before = null,
        bool acts = true
    ) =>
        FundImports.Fails(
            Fixture,
            FundImports.Worker(acts, OwedEarlier),
            lines ?? [],
            async file =>
            {
                _downloaded.Add(file);
                if (onDownload != null)
                    await onDownload(file);
            },
            before == null ? [] : [before]
        );

    private async Task<EquityListing> SeedFund()
    {
        var fund = Fund(DbContext, new DateOnly(2024, 6, 3));
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        return fund;
    }

    [Fact]
    public async Task Rewind_AnEarlierFileIsAskedForMeanwhile_ReadsIt()
    {
        await SeedFund();
        await SetState(FtdImportService.ListedRecordSweepCursorName, Floor(new(2024, 6, 16)));
        await Owe(OwedFirst);
        // The rewind has read what is owed and is finding out which tickers it can read again.
        var before = new FundImports.BeforeCommand(
            sql => sql.Contains("\"EquityListing\""),
            () => Owe(OwedEarlier)
        );

        await Import(before: before).BackfillListedRecords(CancellationToken.None);
        await Import().BackfillListedRecords(CancellationToken.None);

        before.Ran.Should().BeTrue();
        _downloaded.Should().Contain(FundImports.FailsFile(OwedEarlier));
        (await Stored(Marker)).Should().BeEmpty("the file it asks for is read");
    }

    [Fact]
    public async Task SkippedTicker_AnEarlierFileIsAskedForMeanwhile_KeepsTheEarlierOne()
    {
        var fund = await SeedFund();
        DbContext.Add(
            new EquityListing
            {
                EquitySecurityId = fund.EquitySecurityId,
                Ticker = Ticker,
                MarketCountryCode = "US",
                MarketIdentifierCode = "XNAS",
                Active = false,
            }
        );
        await DbContext.SaveChangesAsync();
        DateOnly skippedOn = new(2022, 3, 1);
        await SetState(FtdImportService.ListedRecordSweepCursorName, Floor(new(2022, 2, 16)));
        await Owe(OwedFirst);
        var before = new FundImports.BeforeCommand(
            sql =>
                sql.Contains("\"BackfillState\"")
                && (sql.Contains("INSERT INTO") || sql.Contains("UPDATE \"BackfillState\"")),
            () => Owe(OwedEarlier)
        );

        await Import([new(skippedOn, OwnCusip)], before: before)
            .BackfillListedRecords(CancellationToken.None);

        before.Ran.Should().BeTrue();
        (await Stored(Marker)).Should().Equal(Floor(OwedEarlier));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Sweep_ItsPlaceIsMovedBackMeanwhile_KeepsTheEarlierPlace(
        bool hadPlace,
        bool toTheBeginning
    )
    {
        await SeedFund();
        if (hadPlace)
            await SetState(FtdImportService.ListedRecordSweepCursorName, Floor(new(2022, 2, 16)));
        DateTime? movedTo = toTheBeginning ? null : Floor(OwedEarlier);

        await Import(onDownload: _ =>
                SetState(FtdImportService.ListedRecordSweepCursorName, movedTo)
            )
            .BackfillListedRecords(CancellationToken.None);

        (await Stored(FtdImportService.ListedRecordSweepCursorName)).Should().Equal(movedTo);

        _downloaded.Clear();
        await Import().BackfillListedRecords(CancellationToken.None);

        _downloaded[0].Should().Be(toTheBeginning ? "cnsfails201706b.zip" : "cnsfails202001b.zip");
        (await Stored(FtdImportService.ListedRecordSweepCursorName))
            .Should()
            .NotEqual([movedTo], "an undisturbed sweep moves on");
    }

    private async Task<(DateTime? Floor, Guid? Token)> Place()
    {
        var state = await DbContext
            .Set<BackfillState>()
            .AsNoTracking()
            .SingleAsync(row => row.Name == FtdImportService.ListedRecordSweepCursorName);
        return (state.Floor, state.RunToken);
    }

    // A second sweep that takes what is owed and gets no file.
    private async Task SweepWithoutAnswer() =>
        await Import(onDownload: _ =>
                throw new HttpRequestException("Unavailable", null, HttpStatusCode.BadGateway)
            )
            .BackfillListedRecords(CancellationToken.None);

    public enum FirstPlace
    {
        Absent,
        Beginning,
        RightBeforeTheOwedFile,
        BeforeTheOwedFile,
        PastTheOwedFile,
    }

    [Theory]
    [InlineData(FirstPlace.Absent)]
    [InlineData(FirstPlace.Beginning)]
    [InlineData(FirstPlace.RightBeforeTheOwedFile)]
    [InlineData(FirstPlace.BeforeTheOwedFile)]
    [InlineData(FirstPlace.PastTheOwedFile)]
    public async Task Sweep_AnotherTookWhatIsOwedAndFailed_LeavesTheFileToTheNextSweep(
        FirstPlace first
    )
    {
        await SeedFund();
        var files = FailsArchive.GetFileNames(FailsArchive.OldestFileDate);
        var fromTheStart = first is FirstPlace.Absent or FirstPlace.Beginning;
        // The first file this sweep reads, and the owed one.
        var start = fromTheStart ? 0 : 100;
        var owed = first switch
        {
            FirstPlace.RightBeforeTheOwedFile => start,
            FirstPlace.PastTheOwedFile => start - 3,
            _ => start + 2,
        };
        DateTime? place = fromTheStart ? null : FailsArchive.FrontierOf(files[start - 1]);
        if (first != FirstPlace.Absent)
            await SetState(FtdImportService.ListedRecordSweepCursorName, place);
        // This sweep is at the last file it asked for when the pass owes one it has read already.
        var last = files[start + 11];
        var interrupted = false;

        var hasMore = await Import(onDownload: async file =>
            {
                if (file != last)
                    return;
                interrupted = true;
                await SetState(Marker, FailsArchive.FrontierOf(files[owed]));
                await SweepWithoutAnswer();
            })
            .BackfillListedRecords(CancellationToken.None);

        interrupted.Should().BeTrue();
        hasMore.Should().BeTrue("the owed file is still to be read");
        (await Stored(Marker)).Should().BeEmpty();
        var (floor, token) = await Place();
        floor
            .Should()
            .Be(
                first == FirstPlace.PastTheOwedFile
                    ? FailsArchive.FrontierOf(files[owed - 1])
                    : place
            );
        token.Should().NotBeNull();

        _downloaded.Clear();
        await Import().BackfillListedRecords(CancellationToken.None);

        _downloaded.Should().Contain(files[owed]);
        (await Place()).Should().NotBe((floor, token), "an undisturbed sweep moves on");
        (await Place()).Token.Should().Be(token, "only a sweep that takes what is owed marks it");
    }

    [Fact]
    public async Task Sweep_AnotherWentBackAndCameToTheSamePlace_DoesNotMoveOnFromIt()
    {
        await SeedFund();
        var files = FailsArchive.GetFileNames(FailsArchive.OldestFileDate);
        var place = FailsArchive.FrontierOf(files[99]);
        await SetState(FtdImportService.ListedRecordSweepCursorName, place);

        await Import(onDownload: async file =>
            {
                if (file != files[100])
                    return;
                // Twelve files before this place, which one sweep reads.
                await SetState(Marker, FailsArchive.FrontierOf(files[88]));
                await Import().BackfillListedRecords(CancellationToken.None);
                (await Place()).Floor.Should().Be(place);
            })
            .BackfillListedRecords(CancellationToken.None);

        (await Place()).Floor.Should().Be(place);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(null, false)]
    [InlineData("2010-01-01", true)]
    [InlineData("2010-01-01", false)]
    public async Task Rewind_ATickerNamesNoFile_ReadsTheWholeArchive(string floor, bool withAnother)
    {
        await SeedFund();
        DbContext.Add(
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "0000970030",
                Ticker: "OTHR",
                Name: "Sample Other Co"
            )
        );
        await DbContext.SaveChangesAsync();
        await SetState(FtdImportService.ListedRecordSweepCursorName, Floor(new(2024, 6, 16)));
        await SetState(
            "Ftd.SkippedTicker:OTHR",
            floor == null ? null : DateTime.SpecifyKind(DateTime.Parse(floor), DateTimeKind.Utc)
        );
        if (withAnother)
            await Owe(OwedFirst);

        await SweepWithoutAnswer();

        (await Place()).Floor.Should().BeNull();
        (await Stored(Marker)).Should().BeEmpty();
        (await Stored("Ftd.SkippedTicker:OTHR")).Should().BeEmpty();
    }

    [Fact]
    public async Task Sweep_NothingIsTaken_MovesOnWithoutMarkingItsPlace()
    {
        // The only owed file belongs to a ticker no listing has.
        await SeedFund();
        await SetState("Ftd.SkippedTicker:GONE", Floor(OwedEarlier));
        await SetState(FtdImportService.ListedRecordSweepCursorName, Floor(new(2022, 2, 16)));

        await Import().BackfillListedRecords(CancellationToken.None);

        (await Place()).Should().Be((Floor(new(2022, 8, 16)), (Guid?)null));
        (await Stored("Ftd.SkippedTicker:GONE")).Should().Equal(Floor(OwedEarlier));
    }

    [Fact]
    public async Task Rewind_TheWriteFails_KeepsWhatIsOwedForTheRetry()
    {
        await SeedFund();
        var place = Floor(new DateOnly(2024, 6, 16));
        await SetState(FtdImportService.ListedRecordSweepCursorName, place);
        await Owe(OwedFirst);
        await DbContext.Database.ExecuteSqlRawAsync(
            """
            CREATE FUNCTION refuse_test_update() RETURNS trigger LANGUAGE plpgsql AS
                'BEGIN RAISE EXCEPTION ''interrupted''; END';
            CREATE TRIGGER refuse_test_update BEFORE UPDATE ON "BackfillState"
                FOR EACH ROW EXECUTE FUNCTION refuse_test_update();
            """
        );
        try
        {
            await FluentActions
                .Awaiting(() => Import().BackfillListedRecords(CancellationToken.None))
                .Should()
                .ThrowAsync<Exception>();
        }
        finally
        {
            await DbContext.Database.ExecuteSqlRawAsync(
                "DROP FUNCTION refuse_test_update() CASCADE"
            );
        }

        (await Stored(Marker)).Should().Equal(Floor(OwedFirst));
        (await Place()).Should().Be((place, (Guid?)null));
        await Import().BackfillListedRecords(CancellationToken.None);
        _downloaded.Should().Contain(FundImports.FailsFile(OwedFirst));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Import_ARowStoredUnderAnotherSymbol_KeepsItsFiguresOnlyWithTheSettingOn(
        bool acts,
        bool live
    )
    {
        var fund = await SeedFund();
        var month = new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1).AddMonths(-4);
        DateOnly former = month.AddDays(1);
        DateOnly same = month.AddDays(2);
        DateOnly otherCase = month.AddDays(3);
        var stored = false;
        // Filed by another writer once the live import has decided which dates are new.
        async Task Store()
        {
            if (stored)
                return;
            stored = true;
            await using var db = Fixture.CreateDbContext();
            Row(db, Table.FailToDeliver, fund.Id, former, 99, "OLDF");
            Row(db, Table.FailToDeliver, fund.Id, same, 99);
            Row(db, Table.FailToDeliver, fund.Id, otherCase, 99, Ticker.ToLowerInvariant());
            await db.SaveChangesAsync();
        }
        if (!live)
            await Store();
        await SetState(FtdImportService.ListedRecordSweepCursorName, Floor(month.AddDays(-1)));
        var import = Import(
            [new(former, OwnCusip), new(same, OwnCusip), new(otherCase, OwnCusip)],
            file => file == FundImports.FailsFile(former) ? Store() : Task.CompletedTask,
            acts: acts
        );

        if (live)
            await import.Import(CancellationToken.None);
        else
            await import.BackfillListedRecords(CancellationToken.None);

        (await Rows(DbContext, Table.FailToDeliver))
            .Should()
            .BeEquivalentTo([
                (fund.Id, "OLDF", former, acts ? 99L : 5L),
                (fund.Id, Ticker, same, 5L),
                (fund.Id, Ticker.ToLowerInvariant(), otherCase, acts ? 99L : 5L),
            ]);
    }
}
