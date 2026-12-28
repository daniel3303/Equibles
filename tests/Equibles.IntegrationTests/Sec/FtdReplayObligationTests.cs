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
        (await Stored(FtdImportService.ListedRecordSweepCursorName)).Should().Equal(place);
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
