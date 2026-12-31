using System.Globalization;
using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;
using static Equibles.IntegrationTests.Finra.FundSymbolSeed;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// The rows a fund listing carries from the company that used its ticker first: which move to that
/// company, which go, and what keeps the pass from touching any.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReusedFundSymbolServiceTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly FirstTradedOn = new(2024, 6, 3);
    private static readonly DateOnly StartsOn = new(2024, 5, 4);
    private static readonly DateOnly InSpan = new(2019, 6, 3);
    private static readonly DateOnly LastCovered = new(2020, 7, 30);
    private static readonly DateOnly Uncovered = new(2020, 7, 31);
    private static readonly DateOnly OwnDate = new(2024, 6, 10);

    private EquityListing _fund;
    private EquityListing _earlier;

    public static TheoryData<Table> Tables => [.. Enum.GetValues<Table>()];

    private async Task Seed(bool archiveRead = true, bool earlierCompany = true)
    {
        _fund = Fund(DbContext, FirstTradedOn);
        if (earlierCompany)
            _earlier = EarlierCompany(DbContext);
        Settled(DbContext, new(2019, 3, 1), new(2020, 6, 30));
        if (archiveRead)
            ArchiveRead(DbContext);
        await Save();
    }

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private async Task Run(bool acts = true, int times = 1)
    {
        for (var run = 0; run < times; run++)
        {
            await using var db = Fixture.CreateDbContext();
            await Service(db, acts).Refresh(CancellationToken.None);
        }
    }

    private async Task<EquityListingFundSymbolStart> Start() =>
        await DbContext
            .Set<EquityListingFundSymbolStart>()
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.EquityListingId == _fund.Id);

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Refresh_OneEarlierCompanyProven_MovesItsRowsAndWithdrawsTheRest(Table table)
    {
        await Seed();
        Row(DbContext, table, _fund.Id, InSpan, 7);
        Row(DbContext, table, _fund.Id, LastCovered, 8);
        Row(DbContext, table, _fund.Id, Uncovered, 9);
        Row(DbContext, table, _fund.Id, OwnDate, 10);
        // The listing's own history under the symbol it traded as before.
        Row(DbContext, table, _fund.Id, InSpan.AddDays(1), 11, "OLDF");
        await Save();
        var before = await Fingerprint(DbContext);

        await Run();

        (await Fingerprint(DbContext)).Should().Be(before, "a start waits for a second refresh");
        var recorded = await Start();
        recorded.FirstTradedOn.Should().Be(FirstTradedOn);
        recorded.StartsOn.Should().Be(StartsOn);
        recorded.ConfirmedAt.Should().BeNull();
        recorded.OwedBefore.Should().BeNull();

        await Run();

        (await Rows(DbContext, table))
            .Should()
            .BeEquivalentTo([
                (_earlier.Id, Ticker, InSpan, 7L),
                (_earlier.Id, Ticker, LastCovered, 8L),
                (_fund.Id, Ticker, OwnDate, 10L),
                (_fund.Id, "OLDF", InSpan.AddDays(1), 11L),
            ]);
        var acted = await Start();
        acted.ConfirmedAt.Should().NotBeNull();
        acted.OwedBefore.Should().Be(StartsOn);
        acted.WithdrawnFrom.Should().Be(InSpan);
        acted.MovedRows.Should().Be(2);
        acted.WithdrawnRows.Should().Be(1);

        var after = await Fingerprint(DbContext);
        await Run();

        (await Fingerprint(DbContext)).Should().Be(after, "a repeated pass has nothing to do");
        (await Start())
            .Should()
            .BeEquivalentTo(acted, options => options.Excluding(row => row.Listing));
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Refresh_EarlierCompanyHasARowForTheDate_KeepsItsRowAndDropsTheFunds(
        Table table
    )
    {
        await Seed();
        Row(DbContext, table, _fund.Id, InSpan, 7);
        Row(DbContext, table, _earlier.Id, InSpan, 7);
        Row(DbContext, table, _fund.Id, InSpan.AddDays(1), 8);
        Row(DbContext, table, _earlier.Id, InSpan.AddDays(1), 80);
        await Save();

        await Run(times: 2);

        (await Rows(DbContext, table))
            .Should()
            .BeEquivalentTo([
                (_earlier.Id, Ticker, InSpan, 7L),
                (_earlier.Id, Ticker, InSpan.AddDays(1), 80L),
            ]);
        var start = await Start();
        start.MovedRows.Should().Be(0);
        start.WithdrawnRows.Should().Be(0);
        start.IdenticalCollisions.Should().Be(1);
        start.ConflictingCollisions.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Refresh_EarlierNumberUnknown_WithdrawsTheEarlyRows(Table table)
    {
        await Seed(earlierCompany: false);
        Row(DbContext, table, _fund.Id, InSpan, 7);
        Row(DbContext, table, _fund.Id, OwnDate, 10);
        await Save();

        await Run(times: 2);

        (await Rows(DbContext, table)).Should().Equal((_fund.Id, Ticker, OwnDate, 10L));
        (await Start()).WithdrawnRows.Should().Be(1);
    }

    [Theory]
    [InlineData(Table.DailyShortVolume, 1)]
    [InlineData(Table.ShortInterest, 1)]
    [InlineData(Table.FailToDeliver, 1)]
    [InlineData(Table.OffExchangeVolume, 7)]
    public async Task Refresh_RowsAtTheStart_CountFromTheirLastDay(Table table, int daysCovered)
    {
        await Seed(earlierCompany: false);
        var firstOwn = StartsOn.AddDays(1 - daysCovered);
        Row(DbContext, table, _fund.Id, firstOwn.AddDays(-1));
        Row(DbContext, table, _fund.Id, firstOwn);
        await Save();

        await Run(times: 2);

        (await Rows(DbContext, table)).Select(row => row.Date).Should().Equal(firstOwn);
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Refresh_ArchiveNotReadThrough_ChangesNoRow(Table table)
    {
        await Seed(archiveRead: false);
        Row(DbContext, table, _fund.Id, InSpan);
        await Save();
        var before = await Fingerprint(DbContext);

        await Run(times: 3);

        (await Fingerprint(DbContext)).Should().Be(before);
        (await Start()).ConfirmedAt.Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Refresh_FirstPriceChanges_WaitsForAnotherRefreshAgain(Table table)
    {
        await Seed();
        Row(DbContext, table, _fund.Id, InSpan);
        await Save();
        await Run();
        Price(DbContext, _fund.Id, FirstTradedOn.AddDays(-10));
        await Save();
        var before = await Fingerprint(DbContext);

        await Run();

        (await Fingerprint(DbContext)).Should().Be(before);
        var moved = await Start();
        moved.FirstTradedOn.Should().Be(FirstTradedOn.AddDays(-10));
        moved.ConfirmedAt.Should().BeNull();

        await Run();

        (await Rows(DbContext, table)).Select(row => row.Listing).Should().Equal(_earlier.Id);
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Refresh_AWriteFails_LeavesTheListingUnchanged(Table table)
    {
        await Seed();
        foreach (var each in Enum.GetValues<Table>())
        {
            Row(DbContext, each, _fund.Id, InSpan, 7);
            Row(DbContext, each, _fund.Id, Uncovered, 9);
        }
        await Save();
        await Run();
        var before = await Fingerprint(DbContext);
        await DbContext.Database.ExecuteSqlRawAsync(
            $"""
            CREATE FUNCTION refuse_test_delete() RETURNS trigger LANGUAGE plpgsql AS
                'BEGIN RAISE EXCEPTION ''interrupted''; END';
            CREATE TRIGGER refuse_test_delete BEFORE DELETE ON "{table}"
                FOR EACH ROW EXECUTE FUNCTION refuse_test_delete();
            """
        );
        try
        {
            await FluentActions.Awaiting(() => Run()).Should().ThrowAsync<Exception>();
        }
        finally
        {
            await DbContext.Database.ExecuteSqlRawAsync(
                "DROP FUNCTION refuse_test_delete() CASCADE"
            );
        }

        (await Fingerprint(DbContext)).Should().Be(before);
        (await Start()).WithdrawnFrom.Should().BeNull();
    }

    [Fact]
    public async Task Refresh_StartContradictedBeforeItActed_TakesNoRowAndReopensNothing()
    {
        await Seed();
        Settled(DbContext, StartsOn.AddDays(-200), StartsOn, "987654109");
        Row(DbContext, Table.ShortInterest, _fund.Id, InSpan);
        ReadPartitions(StartsOn.AddDays(-210), StartsOn.AddDays(-1));
        await Save();
        var before = await Fingerprint(DbContext);

        await Run(acts: false, times: 2);
        await Run(times: 2);

        (await Fingerprint(DbContext)).Should().Be(before);
        var start = await Start();
        start.ConfirmedAt.Should().NotBeNull();
        start.OwedBefore.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refresh_StartThatNeverActedMovesEarlier_TakesTheNewValueAndReopensNothing(
        bool acts
    )
    {
        await Seed();
        Row(DbContext, Table.DailyShortVolume, _fund.Id, InSpan);
        await Save();
        await Run(acts: false, times: 2);
        (await Start()).ConfirmedAt.Should().NotBeNull();
        DateOnly firstTradedOn = new(2023, 1, 31);
        DateOnly startsOn = new(2023, 1, 1);
        Price(DbContext, _fund.Id, firstTradedOn);
        ReadPartitions(new DateOnly(2023, 3, 6), StartsOn.AddDays(-1));
        await Save();
        var before = await Fingerprint(DbContext);

        await Run(acts);

        (await Fingerprint(DbContext)).Should().Be(before);
        var moved = await Start();
        moved.FirstTradedOn.Should().Be(firstTradedOn);
        moved.StartsOn.Should().Be(startsOn);
        moved.OwedBefore.Should().BeNull();

        var logger = Substitute.For<ILogger<ReusedFundSymbolService>>();
        await using (var db = Fixture.CreateDbContext())
            await Service(db, acts: false, logger).Refresh(CancellationToken.None);
        Logged(logger)
            .Should()
            .Contain(line =>
                line.Contains(
                    $"before {startsOn.ToString(CultureInfo.InvariantCulture)} (would do)"
                ) && line.Contains("daily short-volume: 1 early rows, 1 moved")
            );
        (await Fingerprint(DbContext)).Should().Be(before);
    }

    private static List<string> Logged(ILogger logger) =>
        logger
            .ReceivedCalls()
            .Select(call => call.GetArguments().ElementAtOrDefault(2)?.ToString() ?? "")
            .ToList();

    [Fact]
    public async Task Refresh_NotAnInvestmentCompanyOrHistoryIncomplete_RecordsNoStart()
    {
        await Seed();
        await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _fund.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.PriceHistoryBackfilled, false));
        await Run();
        (await Start()).Should().BeNull();

        await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _fund.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.PriceHistoryBackfilled, true));
        await DbContext
            .Set<EquityIssuer>()
            .IgnoreAutoIncludes()
            .Where(issuer => issuer.Name == "Sample Fund Trust")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.EntityType, "operating"));
        await Run();
        (await Start()).Should().BeNull();
    }

    [Fact]
    public async Task Refresh_RetiredFund_StillGetsItsStart()
    {
        await Seed();
        await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _fund.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Active, false));

        await Run();

        (await Start()).StartsOn.Should().Be(StartsOn);
    }

    // A symbol start on the fund's listing that already withdrew rows and still rests on its evidence.
    private async Task SeedCoverPageStart()
    {
        DbContext.Add(
            new EquityListingSymbolStart
            {
                EquityListingId = _fund.Id,
                Ticker = Ticker,
                StartsOn = FirstTradedOn,
                EarlierHolderFrom = new DateOnly(2019, 3, 4),
                EarlierHolderThrough = new DateOnly(2020, 6, 30),
                WithdrawnFrom = new DateOnly(2019, 3, 4),
                EvidenceSource = ListingSymbolStartService.EvidenceSource,
            }
        );
        DbContext.Add(
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = await DbContext
                    .Set<EquityListing>()
                    .Where(listing => listing.Id == _earlier.Id)
                    .Select(listing => listing.Security.EquityIssuerId)
                    .SingleAsync(),
                Ticker = Ticker,
                FiledDate = new DateOnly(2019, 8, 1),
                SourceDocumentId = Guid.NewGuid(),
                AccessionNumber = "0000970002-19-000001",
            }
        );
        Row(DbContext, Table.DailyShortVolume, _fund.Id, InSpan, 7);
        Row(DbContext, Table.DailyShortVolume, _fund.Id, StartsOn.AddDays(16), 8);
        Row(DbContext, Table.DailyShortVolume, _fund.Id, OwnDate, 10);
        await Save();
    }

    private async Task RefreshSymbolStarts(bool acts)
    {
        await using var db = Fixture.CreateDbContext();
        await SymbolStarts(db, acts).Refresh(CancellationToken.None);
    }

    [Fact]
    public async Task SymbolStarts_FundStartNotActedOn_WithdrawNothingUntilItIs()
    {
        await Seed();
        await SeedCoverPageStart();
        await Run();
        await RefreshSymbolStarts(acts: true);
        (await Rows(DbContext, Table.DailyShortVolume))
            .Should()
            .HaveCount(3, "an unconfirmed fund start still has rows to move");

        // Confirmed, but no enabled refresh has recorded it or acted on it yet.
        await DbContext
            .Set<EquityListingFundSymbolStart>()
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ConfirmedAt, DateTime.UtcNow));
        await RefreshSymbolStarts(acts: true);
        (await Rows(DbContext, Table.DailyShortVolume)).Should().HaveCount(3);

        await Run();
        await RefreshSymbolStarts(acts: true);

        (await Rows(DbContext, Table.DailyShortVolume))
            .Should()
            .BeEquivalentTo([(_earlier.Id, Ticker, InSpan, 7L), (_fund.Id, Ticker, OwnDate, 10L)]);
    }

    // The fund pass failed before it could record the start, or its new value.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SymbolStarts_FundStartNotRecordedYet_WithdrawNothingUntilItIs(bool outdated)
    {
        await Seed();
        await SeedCoverPageStart();
        if (outdated)
        {
            // Contradicted as recorded, so by itself it would protect nothing.
            DateOnly recordedStart = new(2024, 9, 1);
            Settled(DbContext, recordedStart.AddDays(-10), recordedStart, "987654109");
            DbContext.Add(
                new EquityListingFundSymbolStart
                {
                    EquityListingId = _fund.Id,
                    Ticker = Ticker,
                    FirstTradedOn = recordedStart.AddDays(30),
                    StartsOn = recordedStart,
                    ConfirmedAt = DateTime.UtcNow,
                }
            );
            await Save();
        }

        await RefreshSymbolStarts(acts: true);
        (await Rows(DbContext, Table.DailyShortVolume)).Should().HaveCount(3);

        await Run(times: 2);
        await RefreshSymbolStarts(acts: true);
        (await Rows(DbContext, Table.DailyShortVolume))
            .Should()
            .BeEquivalentTo([(_earlier.Id, Ticker, InSpan, 7L), (_fund.Id, Ticker, OwnDate, 10L)]);
    }

    [Fact]
    public async Task SymbolStarts_FundsCannotBeRead_WithdrawNothing()
    {
        await Seed();
        await SeedCoverPageStart();
        var before = await Fingerprint(DbContext);
        var unreadable = new FundImports.BeforeCommand(
            sql => sql.Contains("\"EquityDailyStockPrice\""),
            () => throw new TimeoutException("interrupted")
        );
        await using var db = Fixture.CreateDbContext(builder =>
            builder.AddInterceptors(unreadable)
        );

        await FluentActions
            .Awaiting(() => SymbolStarts(db).Refresh(CancellationToken.None))
            .Should()
            .ThrowAsync<Exception>();

        (await Fingerprint(DbContext)).Should().Be(before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SymbolStarts_ContradictedFundStart_WithdrawAsWithoutIt(bool acted)
    {
        await Seed();
        if (acted)
            await Run(times: 2);
        Settled(DbContext, StartsOn.AddDays(-90), StartsOn, "987654109");
        await SeedCoverPageStart();
        await Run(times: 2);
        (await Start()).OwedBefore.Should().NotBe(StartsOn);

        if (acted)
        {
            // While the reopened dates are still owed in FinraListingCoverage, cover-page starts
            // hold off withdrawing until the backfill completes.
            await RefreshSymbolStarts(acts: true);
            (await Rows(DbContext, Table.DailyShortVolume)).Should().HaveCount(3);

            await DbContext
                .Set<FinraListingCoverage>()
                .ExecuteUpdateAsync(set =>
                    set.SetProperty(r => r.OwedFrom, (DateOnly?)null)
                        .SetProperty(r => r.OwedThrough, (DateOnly?)null)
                        .SetProperty(r => r.OwedSince, (DateTime?)null)
                );
        }

        await RefreshSymbolStarts(acts: true);

        (await Rows(DbContext, Table.DailyShortVolume))
            .Should()
            .Equal((_fund.Id, Ticker, OwnDate, 10L));
    }

    [Fact]
    public async Task SymbolStarts_ArchiveNotReadThrough_WithdrawNothing()
    {
        await Seed(archiveRead: false);
        await SeedCoverPageStart();
        await Run(times: 2);

        await RefreshSymbolStarts(acts: true);

        (await Rows(DbContext, Table.DailyShortVolume)).Should().HaveCount(3);
    }

    [Fact]
    public async Task SettingOff_OnlyTheNewTableChangesAndSymbolStartsWithdrawAsBefore()
    {
        await Seed();
        foreach (var table in Enum.GetValues<Table>().Except([Table.DailyShortVolume]))
        {
            Row(DbContext, table, _fund.Id, InSpan, 7);
            Row(DbContext, table, _fund.Id, Uncovered, 9);
        }
        await SeedCoverPageStart();
        var before = await Fingerprint(DbContext);

        await Run(acts: false, times: 3);

        (await Fingerprint(DbContext)).Should().Be(before);
        var start = await Start();
        start.ConfirmedAt.Should().NotBeNull();
        start.WithdrawnFrom.Should().BeNull();
        start.MovedRows.Should().Be(0);

        await RefreshSymbolStarts(acts: false);

        (await Rows(DbContext, Table.DailyShortVolume))
            .Should()
            .Equal((_fund.Id, Ticker, OwnDate, 10L));
        (await Rows(DbContext, Table.ShortInterest)).Should().BeEmpty();
        (await Rows(DbContext, Table.FailToDeliver)).Should().HaveCount(2);
    }

    [Fact]
    public async Task SettingOff_StartThatActedChanges_PreviewsTheNewValueAndKeepsWhatItOwes()
    {
        await Seed();
        Row(DbContext, Table.DailyShortVolume, _fund.Id, InSpan);
        await Save();
        await Run(times: 2);
        // A date the old start covered and the new one does too, filed again while the setting is off.
        Row(DbContext, Table.DailyShortVolume, _fund.Id, InSpan.AddDays(1));
        Price(DbContext, _fund.Id, new DateOnly(2023, 1, 31));
        await Save();
        var before = await Fingerprint(DbContext);

        await Run(acts: false);
        var logger = Substitute.For<ILogger<ReusedFundSymbolService>>();
        await using (var db = Fixture.CreateDbContext())
            await Service(db, acts: false, logger).Refresh(CancellationToken.None);

        (await Fingerprint(DbContext)).Should().Be(before);
        var start = await Start();
        start.StartsOn.Should().Be(new DateOnly(2023, 1, 1));
        start.OwedBefore.Should().Be(StartsOn);
        start.WithdrawnFrom.Should().Be(InSpan);
        Logged(logger)
            .Should()
            .Contain(line =>
                line.Contains("before 01/01/2023 (would do)")
                && line.Contains("daily short-volume: 1 early rows, 1 moved")
            );
    }

    [Fact]
    public async Task Refresh_StartMovesEarlierOrLifts_ReopensOnlyTheDatesThatAreTheFundsAgain()
    {
        await Seed();
        Row(DbContext, Table.DailyShortVolume, _fund.Id, InSpan);
        await Save();
        await Run(times: 2);
        var partitions = new[] { InSpan, new DateOnly(2023, 3, 6), new DateOnly(2024, 5, 6) };
        ReadPartitions(partitions);
        // The new start is 1 January 2023.
        Price(DbContext, _fund.Id, new DateOnly(2023, 1, 31));
        await Save();

        await Run();

        (await WholeUniversePartitions()).Should().HaveCount(6);
        (await FilteredPartitions()).Should().Equal(InSpan, InSpan, partitions[2], partitions[2]);
        var movedCoverage = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .SingleAsync(row =>
                row.Dataset == ShortVolumeImportService.Dataset
                && row.EquityListingId == _fund.Id
                && row.SourceTicker == Ticker
            );
        movedCoverage.OwedFrom.Should().Be(new DateOnly(2023, 1, 1));
        movedCoverage.OwedThrough.Should().Be(StartsOn.AddDays(-1));
        (await ReplayFrom()).Should().Be(new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        (await Start()).OwedBefore.Should().Be(new DateOnly(2023, 1, 1));

        await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _fund.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.IsReferenceListed, false));
        await Run();

        (await Start()).Should().BeNull();
        (await WholeUniversePartitions()).Should().HaveCount(6);
        (await FilteredPartitions()).Should().Equal(partitions[2], partitions[2]);
        var liftedCoverage = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .SingleAsync(row =>
                row.Dataset == ShortVolumeImportService.Dataset
                && row.EquityListingId == _fund.Id
                && row.SourceTicker == Ticker
            );
        liftedCoverage.OwedFrom.Should().Be(InSpan);
        liftedCoverage.OwedThrough.Should().Be(StartsOn.AddDays(-1));
        (await ReplayFrom()).Should().Be(new DateTime(2019, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        (await Rows(DbContext, Table.DailyShortVolume))
            .Should()
            .OnlyContain(row => row.Listing == _earlier.Id, "a moved row stays where it is");
    }

    // Every daily and weekly file of the dates is read and complete.
    private void ReadPartitions(params DateOnly[] dates)
    {
        foreach (
            var dataset in new[]
            {
                ShortVolumeImportService.Dataset,
                OffExchangeVolumeImportService.Dataset,
            }
        )
        foreach (var date in dates)
        {
            DbContext.Add(
                new FinraImportPartition
                {
                    Dataset = dataset,
                    ScopeKey = FinraImportScope.WholeUniverseKey,
                    PartitionDate = date,
                    ImportedAt = DateTime.UtcNow,
                }
            );
            DbContext.Add(
                new FinraImportPartition
                {
                    Dataset = dataset,
                    ScopeKey = FinraImportScope.ListingFilterPrefix + "test",
                    PartitionDate = date,
                    ImportedAt = DateTime.UtcNow,
                }
            );
        }
    }

    [Fact]
    public async Task Refresh_StartContradictedAfterItActed_ReopensEachStretchOnce()
    {
        await Seed();
        Row(DbContext, Table.DailyShortVolume, _fund.Id, InSpan);
        await Save();
        await Run(times: 2);
        DateOnly early = new(2023, 11, 1);
        DateOnly later = new(2024, 1, 15);
        DateOnly own = new(2024, 5, 6);
        ReadPartitions(early, later, StartsOn.AddDays(-1), own);
        Settled(DbContext, new(2024, 1, 31), OwnDate, "987654109");
        await Save();
        var before = await Fingerprint(DbContext);

        await Run(acts: false, times: 2);

        (await Fingerprint(DbContext)).Should().Be(before);
        (await Start())
            .OwedBefore.Should()
            .Be(StartsOn, "nothing is reopened with the setting off");

        await Run();

        (await WholeUniversePartitions()).Should().HaveCount(8);
        (await FilteredPartitions()).Should().Equal(early, early, own, own);
        var firstCoverage = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .SingleAsync(row =>
                row.Dataset == ShortVolumeImportService.Dataset
                && row.EquityListingId == _fund.Id
                && row.SourceTicker == Ticker
            );
        firstCoverage.OwedFrom.Should().Be(new DateOnly(2024, 1, 1));
        firstCoverage.OwedThrough.Should().Be(StartsOn.AddDays(-1));
        (await ReplayFrom()).Should().Be(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var returned = await Start();
        returned.OwedBefore.Should().Be(new DateOnly(2024, 1, 1));
        (await Rows(DbContext, Table.DailyShortVolume))
            .Should()
            .OnlyContain(row => row.Listing == _earlier.Id, "a moved row stays where it is");

        foreach (
            var dataset in new[]
            {
                ShortVolumeImportService.Dataset,
                OffExchangeVolumeImportService.Dataset,
            }
        )
            DbContext.Add(
                new FinraImportPartition
                {
                    Dataset = dataset,
                    ScopeKey = FinraImportScope.ListingFilterPrefix + "test",
                    PartitionDate = later,
                    ImportedAt = DateTime.UtcNow,
                }
            );
        await DbContext.Set<FinraListingCoverage>().ExecuteDeleteAsync();
        await Save();
        var after = await Fingerprint(DbContext);
        await Run();

        (await Fingerprint(DbContext)).Should().Be(after, "a repeated pass has nothing to return");
        (await DbContext.Set<FinraListingCoverage>().CountAsync()).Should().Be(0);
        (await Start())
            .Should()
            .BeEquivalentTo(returned, options => options.Excluding(row => row.Listing));

        Settled(DbContext, new(2023, 10, 15), OwnDate, "876543218");
        await Save();
        await Run();

        (await WholeUniversePartitions()).Should().HaveCount(8);
        (await FilteredPartitions()).Should().Equal(later, later, own, own);
        var secondCoverage = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .SingleAsync(row =>
                row.Dataset == ShortVolumeImportService.Dataset
                && row.EquityListingId == _fund.Id
                && row.SourceTicker == Ticker
            );
        secondCoverage.OwedFrom.Should().Be(new DateOnly(2023, 9, 15));
        secondCoverage.OwedThrough.Should().Be(new DateOnly(2023, 12, 31));
        (await Start()).OwedBefore.Should().Be(new DateOnly(2023, 9, 15));
    }

    [Fact]
    public async Task Refresh_ShortInterestAnotherWriterOwns_StaysAndIsExcluded()
    {
        await Seed();
        DbContext.Add(
            new ShortInterest
            {
                EquityListingId = _fund.Id,
                ListedTicker = Ticker,
                SettlementDate = InSpan,
                CurrentShortPosition = 7,
                OtcExtensionId = Guid.NewGuid(),
            }
        );
        await Save();
        await Run();
        var alone = await Fingerprint(DbContext);
        await Run();
        (await Fingerprint(DbContext)).Should().Be(alone, "it is no early row by itself");

        Row(DbContext, Table.ShortInterest, _fund.Id, InSpan.AddDays(1), 8);
        await Save();
        var logger = Substitute.For<ILogger<ReusedFundSymbolService>>();
        await using (var db = Fixture.CreateDbContext())
            await Service(db, logger: logger).Refresh(CancellationToken.None);

        (await Rows(DbContext, Table.ShortInterest))
            .Should()
            .BeEquivalentTo([
                (_fund.Id, Ticker, InSpan, 7L),
                (_earlier.Id, Ticker, InSpan.AddDays(1), 8L),
            ]);
        Logged(logger)
            .Should()
            .Contain(line =>
                line.Contains("short-interest: 1 early rows, 1 moved")
                && line.Contains("1 excluded")
            );
    }

    private Task<List<DateOnly>> WholeUniversePartitions() =>
        DbContext
            .Set<FinraImportPartition>()
            .Where(row => row.ScopeKey == FinraImportScope.WholeUniverseKey)
            .OrderBy(row => row.PartitionDate)
            .Select(row => row.PartitionDate)
            .ToListAsync();

    private Task<List<DateOnly>> FilteredPartitions() =>
        DbContext
            .Set<FinraImportPartition>()
            .Where(row => row.ScopeKey == FinraImportScope.ListingFilterPrefix + "test")
            .OrderBy(row => row.PartitionDate)
            .Select(row => row.PartitionDate)
            .ToListAsync();

    private Task<DateTime?> ReplayFrom() =>
        DbContext
            .Set<BackfillState>()
            .Where(state => state.Name == "Ftd.SkippedTicker:" + Ticker)
            .Select(state => state.Floor)
            .SingleAsync();
}
