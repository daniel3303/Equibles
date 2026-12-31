using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Equibles.IntegrationTests.Finra.CompanySymbolSeed;
using Table = Equibles.IntegrationTests.Finra.FundSymbolSeed.Table;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// The rows a company's listing carries from the closed company that used its ticker first: what the
/// daily check stores about them, which of them move once it is allowed to, and what it never touches.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReusedCompanySymbolServiceTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly DelistedOn = new(2020, 6, 30);
    private static readonly DateOnly FirstSettledOn = new(2019, 3, 1);
    private static readonly DateOnly LastSettledOn = new(2020, 6, 30);
    private static readonly DateOnly StartsOn = new(2020, 7, 1);
    private static readonly DateOnly HeldFrom = new(2022, 2, 1);

    // Mondays, so a weekly row covers the same week.
    private static readonly DateOnly InSpan = new(2019, 6, 3);
    private static readonly DateOnly BeforeSpan = new(2018, 11, 5);
    private static readonly DateOnly Between = new(2021, 3, 1);
    private static readonly DateOnly OwnDate = new(2022, 6, 6);

    private EquityListing _active;
    private EquityListing _closed;

    // The fails move with the archive instead, row by row.
    private static readonly Table[] Moved =
    [
        Table.DailyShortVolume,
        Table.ShortInterest,
        Table.OffExchangeVolume,
    ];

    public static TheoryData<Table> MovedTables => [.. Moved];

    private async Task Seed(DateOnly? delistedOn = null, string closedCusip = ClosedCusip)
    {
        _active = ActiveCompany(DbContext);
        _closed = ClosedCompany(DbContext, delistedOn ?? DelistedOn, closedCusip);
        Settled(DbContext, closedCusip, FirstSettledOn, LastSettledOn);
        Settled(DbContext, ActiveCusip, HeldFrom, new(2024, 5, 1));
        FundSymbolSeed.ArchiveRead(DbContext);
        await Save();
    }

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private async Task Run(bool acts, int times = 1)
    {
        for (var run = 0; run < times; run++)
        {
            await using var db = Fixture.CreateDbContext();
            await Service(db, acts).Refresh(CancellationToken.None);
        }
    }

    private Task<EquityListingCompanySymbolStart> Start() =>
        DbContext
            .Set<EquityListingCompanySymbolStart>()
            .AsNoTracking()
            .SingleOrDefaultAsync(row => row.EquityListingId == _active.Id);

    private async Task<
        List<(CompanySymbolRowOutcome Outcome, Guid? Closed, DateOnly Date)>
    > Preview(Table table)
    {
        var dataset = table switch
        {
            Table.DailyShortVolume => CompanySymbolDataset.DailyShortVolume,
            Table.ShortInterest => CompanySymbolDataset.ShortInterest,
            Table.OffExchangeVolume => CompanySymbolDataset.OffExchangeVolume,
            _ => CompanySymbolDataset.FailsToDeliver,
        };
        var rows = await DbContext
            .Set<EquityListingCompanySymbolRows>()
            .AsNoTracking()
            .Where(row => row.EquityListingId == _active.Id && row.Dataset == dataset)
            .ToListAsync();
        return rows.SelectMany(row =>
                row.Dates.Select(date => (row.Outcome, row.ClosedEquityListingId, date))
            )
            .ToList();
    }

    private Task<List<(Guid Listing, string Ticker, DateOnly Date, long Figure)>> Rows(
        Table table
    ) => FundSymbolSeed.Rows(DbContext, table);

    private void SeedOneRowOfEachKind(Table table)
    {
        Row(DbContext, table, _active.Id, InSpan, 7);
        Row(DbContext, table, _active.Id, InSpan.AddDays(7), 8);
        Row(DbContext, table, _closed.Id, InSpan.AddDays(7), 8);
        Row(DbContext, table, _active.Id, InSpan.AddDays(14), 9);
        Row(DbContext, table, _closed.Id, InSpan.AddDays(14), 90);
        Row(DbContext, table, _active.Id, BeforeSpan, 10);
        Row(DbContext, table, _active.Id, Between, 11);
        Row(DbContext, table, _active.Id, OwnDate, 12);
        // The listing's own history under the symbol it traded as before.
        Row(DbContext, table, _active.Id, InSpan.AddDays(21), 13, "OLDN");
    }

    [Fact]
    public async Task SettingOff_StoresWhatItWouldDoAndChangesNoOtherTable()
    {
        await Seed();
        foreach (var table in Enum.GetValues<Table>())
            SeedOneRowOfEachKind(table);
        await Save();
        var before = await EveryOtherTable(DbContext);

        await Run(acts: false, times: 3);

        (await EveryOtherTable(DbContext)).Should().Equal(before);
        var start = await Start();
        start.StartsOn.Should().Be(StartsOn);
        start.Unresolved.Should().BeNull();
        start.ClosedEquityListingId.Should().Be(_closed.Id);
        start.ProvenCusips.Should().Equal(ClosedCusip);
        start.HeldFrom.Should().Be(HeldFrom);
        start.ConfirmedAt.Should().NotBeNull();
        start.OwedBefore.Should().BeNull();
        start.WithdrawnFrom.Should().BeNull();
        start.MovedRows.Should().Be(0);
        foreach (var table in Enum.GetValues<Table>())
            (await Preview(table))
                .Should()
                .BeEquivalentTo(
                    new (CompanySymbolRowOutcome, Guid?, DateOnly)[]
                    {
                        (CompanySymbolRowOutcome.Moves, _closed.Id, InSpan),
                        (CompanySymbolRowOutcome.IdenticalDuplicate, _closed.Id, InSpan.AddDays(7)),
                        (
                            CompanySymbolRowOutcome.ConflictingDuplicate,
                            _closed.Id,
                            InSpan.AddDays(14)
                        ),
                        (CompanySymbolRowOutcome.NoNumber, null, BeforeSpan),
                        (CompanySymbolRowOutcome.BetweenHolders, null, Between),
                    }
                );
    }

    [Fact]
    public async Task SettingOff_ARepeatedRun_LeavesThePreviewAsItIs()
    {
        await Seed();
        SeedOneRowOfEachKind(Table.DailyShortVolume);
        await Save();
        await Run(acts: false, times: 2);
        var start = await Start();
        var rows = await DbContext
            .Set<EquityListingCompanySymbolRows>()
            .AsNoTracking()
            .OrderBy(row => row.Id)
            .ToListAsync();

        await Run(acts: false);

        (await Start())
            .Should()
            .BeEquivalentTo(
                start,
                options =>
                    options
                        .Excluding(row => row.Listing)
                        .Excluding(row => row.ClosedListing)
                        .Excluding(row => row.CheckedAt)
            );
        (
            await DbContext
                .Set<EquityListingCompanySymbolRows>()
                .AsNoTracking()
                .OrderBy(row => row.Id)
                .ToListAsync()
        )
            .Should()
            .BeEquivalentTo(
                rows,
                options => options.Excluding(row => row.Listing).Excluding(row => row.ClosedListing)
            );
    }

    [Theory]
    [MemberData(nameof(MovedTables))]
    public async Task SettingOn_MovesProvenRowsAndLeavesTheRest(Table table)
    {
        await Seed();
        SeedOneRowOfEachKind(table);
        await Save();
        var before = await Rows(table);

        await Run(acts: true);

        (await Rows(table)).Should().BeEquivalentTo(before, "a start waits for a second refresh");
        (await Start()).OwedBefore.Should().BeNull();

        await Run(acts: true);

        (await Rows(table))
            .Should()
            .BeEquivalentTo([
                (_closed.Id, Ticker, InSpan, 7L),
                (_closed.Id, Ticker, InSpan.AddDays(7), 8L),
                (_closed.Id, Ticker, InSpan.AddDays(14), 90L),
                (_active.Id, Ticker, BeforeSpan, 10L),
                (_active.Id, Ticker, Between, 11L),
                (_active.Id, Ticker, OwnDate, 12L),
                (_active.Id, "OLDN", InSpan.AddDays(21), 13L),
            ]);
        var acted = await Start();
        acted.OwedBefore.Should().Be(StartsOn);
        acted.WithdrawnFrom.Should().Be(InSpan);
        acted.MovedRows.Should().Be(1);
        acted.IdenticalDuplicates.Should().Be(1);
        acted.ConflictingDuplicates.Should().Be(1);
        (await Preview(table))
            .Should()
            .BeEquivalentTo(
                new (CompanySymbolRowOutcome, Guid?, DateOnly)[]
                {
                    (CompanySymbolRowOutcome.NoNumber, null, BeforeSpan),
                    (CompanySymbolRowOutcome.BetweenHolders, null, Between),
                }
            );

        var after = await EveryOtherTable(DbContext);
        await Run(acts: true);

        (await EveryOtherTable(DbContext)).Should().Equal(after, "a repeated pass has no work");
        (await Start())
            .Should()
            .BeEquivalentTo(
                acted,
                options =>
                    options
                        .Excluding(row => row.Listing)
                        .Excluding(row => row.ClosedListing)
                        .Excluding(row => row.CheckedAt)
            );
    }

    // The recorded delisting date finds the closed listing and says nothing about its last row.
    [Theory]
    [InlineData(1)]
    [InlineData(120)]
    public async Task OldNumberSettlesOnAfterTheDelisting_ItsLastDayStillMoves(int daysAfter)
    {
        await Seed(delistedOn: LastSettledOn.AddDays(-daysAfter));
        Row(DbContext, Table.DailyShortVolume, _active.Id, LastSettledOn, 7);
        await Save();

        await Run(acts: true, times: 2);

        (await Start()).StartsOn.Should().Be(LastSettledOn.AddDays(1));
        (await Rows(Table.DailyShortVolume))
            .Should()
            .Equal((_closed.Id, Ticker, LastSettledOn, 7L));
    }

    // Each case ends without a start, so neither the check nor an enabled pass may touch a row.
    private async Task NothingMoves(CompanySymbolUnresolvedReason reason)
    {
        foreach (var table in Enum.GetValues<Table>())
            Row(DbContext, table, _active.Id, InSpan, 7);
        await Save();
        var before = await EveryOtherTable(DbContext);

        await Run(acts: true, times: 3);

        (await EveryOtherTable(DbContext)).Should().Equal(before);
        var start = await Start();
        start.StartsOn.Should().BeNull();
        start.Unresolved.Should().Be(reason);
        start.OwedBefore.Should().BeNull();
    }

    [Fact]
    public async Task OldNumberSharesTheActiveIssuerPart_IsListedAndUntouched()
    {
        await Seed(closedCusip: "900000208");

        await NothingMoves(CompanySymbolUnresolvedReason.SameIssuer);

        (await Preview(Table.FailToDeliver))
            .Should()
            .Equal((CompanySymbolRowOutcome.NoStart, null, InSpan));
    }

    [Fact]
    public async Task NumberResolvesToNobody_IsListedAndUntouched()
    {
        await Seed();
        await DbContext
            .Set<EquitySecurity>()
            .Where(security => security.Cusip == ClosedCusip)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Cusip, (string)null));

        await NothingMoves(CompanySymbolUnresolvedReason.NoProvenNumber);

        foreach (var table in Enum.GetValues<Table>())
            (await Preview(table))
                .Should()
                .Equal((CompanySymbolRowOutcome.UnknownNumber, null, InSpan));
    }

    [Fact]
    public async Task ANumberOnBothSides_IsListedAndUntouched()
    {
        await Seed();
        Settled(DbContext, UnknownCusip, new(2020, 6, 1), StartsOn);

        await NothingMoves(CompanySymbolUnresolvedReason.NumberOnBothSides);
    }

    [Fact]
    public async Task ClosedCompanyHasTwoListingsWithTheTicker_IsListedAndUntouched()
    {
        await Seed();
        DbContext.Add(
            new EquityListing
            {
                EquitySecurityId = _closed.EquitySecurityId,
                Ticker = Ticker,
                MarketCountryCode = "US",
                Active = false,
                DelistedOn = new DateOnly(2018, 1, 5),
            }
        );

        await NothingMoves(CompanySymbolUnresolvedReason.SeveralClosedListings);
    }

    [Theory]
    [InlineData("alias")]
    [InlineData("evidence")]
    [InlineData("retired")]
    public async Task NumberNamedByAnyOtherRecordOfTheClosedCompany_IsItsToo(string record)
    {
        await Seed();
        var issuerId = await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _closed.Id)
            .Select(listing => listing.Security.EquityIssuerId)
            .SingleAsync();
        await DbContext
            .Set<EquitySecurity>()
            .Where(security => security.Cusip == ClosedCusip)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Cusip, (string)null));
        DbContext.Add(
            record switch
            {
                "alias" => new EquityIssuerCusipAlias
                {
                    EquityIssuerId = issuerId,
                    Cusip = ClosedCusip,
                },
                "evidence" => new EquityListingCusipEvidence
                {
                    EquityIssuerId = issuerId,
                    ListedTicker = Ticker,
                    Cusip = ClosedCusip,
                },
                _ => (object)
                    new EquityListingRetirementEvidence
                    {
                        EquityIssuerId = issuerId,
                        ListedTicker = Ticker,
                        DelistedOn = DelistedOn,
                        Cusip = ClosedCusip,
                    },
            }
        );
        await Save();

        await Run(acts: false);

        (await Start()).StartsOn.Should().Be(StartsOn);
    }

    [Theory]
    [MemberData(nameof(MovedTables))]
    public async Task OverlappingNumbers_LeaveTheSharedDaysUnresolved(Table table)
    {
        await Seed();
        Settled(DbContext, UnknownCusip, InSpan, InSpan.AddDays(4));
        Row(DbContext, table, _active.Id, InSpan, 7);
        Row(DbContext, table, _active.Id, InSpan.AddDays(7), 8);
        await Save();

        await Run(acts: true, times: 2);

        (await Rows(table))
            .Should()
            .BeEquivalentTo([
                (_active.Id, Ticker, InSpan, 7L),
                (_closed.Id, Ticker, InSpan.AddDays(7), 8L),
            ]);
        (await Preview(table))
            .Should()
            .Equal((CompanySymbolRowOutcome.SeveralNumbers, null, InSpan));
    }

    [Theory]
    [MemberData(nameof(MovedTables))]
    public async Task TwoClosedCompaniesUsedTheTicker_EachGetsItsOwnRows(Table table)
    {
        await Seed();
        var first = ClosedCompany(DbContext, new(2018, 6, 20), "300000306", "0000980003");
        Settled(DbContext, "300000306", new(2018, 1, 2), new(2018, 6, 20));
        DateOnly earlier = new(2018, 3, 5);
        Row(DbContext, table, _active.Id, earlier, 6);
        Row(DbContext, table, _active.Id, InSpan, 7);
        await Save();

        await Run(acts: true, times: 2);

        (await Rows(table))
            .Should()
            .BeEquivalentTo([(first.Id, Ticker, earlier, 6L), (_closed.Id, Ticker, InSpan, 7L)]);
        (await Start()).ClosedEquityListingId.Should().Be(_closed.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheHolderIsAFund_IsLeftToTheFundRule(bool pricesStored)
    {
        await Seed();
        await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _active.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.IsReferenceListed, true)
                    .SetProperty(row => row.PriceHistoryBackfilled, pricesStored)
            );
        await DbContext
            .Set<EquityIssuer>()
            .IgnoreAutoIncludes()
            .Where(issuer => issuer.Name == "Sample New Co")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.EntityType, "investment"));
        Row(DbContext, Table.DailyShortVolume, _active.Id, InSpan, 7);
        await Save();

        await Run(acts: true, times: 2);

        (await Start()).Should().BeNull();
        (await Rows(Table.DailyShortVolume)).Should().Equal((_active.Id, Ticker, InSpan, 7L));
    }

    [Fact]
    public async Task ArchiveNotReadThrough_StoresNothing()
    {
        await Seed();
        await DbContext.Set<BackfillState>().ExecuteDeleteAsync();

        await Run(acts: true, times: 2);

        (await Start()).Should().BeNull();
    }

    // 30 June 2020 is a Tuesday, and 26 June the last day of a whole week.
    [Fact]
    public async Task Weeks_MoveOnlyWhenEveryTradingDayIsProven()
    {
        await Seed();
        DateOnly whole = new(2020, 6, 22);
        DateOnly cut = new(2020, 6, 29);
        Row(DbContext, Table.OffExchangeVolume, _active.Id, whole, 7);
        Row(DbContext, Table.OffExchangeVolume, _active.Id, cut, 8);
        await Save();

        await Run(acts: true, times: 2);

        (await Rows(Table.OffExchangeVolume))
            .Should()
            .BeEquivalentTo([(_closed.Id, Ticker, whole, 7L), (_active.Id, Ticker, cut, 8L)]);
        (await Preview(Table.OffExchangeVolume))
            .Should()
            .Equal((CompanySymbolRowOutcome.PartOfWeek, null, cut));
    }

    [Fact]
    public async Task ShortInterestAnotherWriterOwns_IsListedAndStays()
    {
        await Seed();
        DbContext.Add(
            new ShortInterest
            {
                EquityListingId = _active.Id,
                ListedTicker = Ticker,
                SettlementDate = InSpan,
                CurrentShortPosition = 7,
                OtcExtensionId = Guid.NewGuid(),
            }
        );
        await Save();

        await Run(acts: true, times: 2);

        (await Rows(Table.ShortInterest)).Should().Equal((_active.Id, Ticker, InSpan, 7L));
        (await Preview(Table.ShortInterest))
            .Should()
            .Equal((CompanySymbolRowOutcome.OtherWriter, null, InSpan));
    }

    [Theory]
    [MemberData(nameof(MovedTables))]
    public async Task AWriteFails_LeavesTheListingUnchanged(Table table)
    {
        await Seed();
        foreach (var each in Moved)
            SeedOneRowOfEachKind(each);
        await Save();
        await Run(acts: true);
        var before = new List<List<(Guid, string, DateOnly, long)>>();
        foreach (var each in Moved)
            before.Add(await Rows(each));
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
            await FluentActions.Awaiting(() => Run(acts: true)).Should().ThrowAsync<Exception>();
        }
        finally
        {
            await DbContext.Database.ExecuteSqlRawAsync(
                "DROP FUNCTION refuse_test_delete() CASCADE"
            );
        }

        var after = new List<List<(Guid, string, DateOnly, long)>>();
        foreach (var each in Moved)
            after.Add(await Rows(each));
        after.Should().BeEquivalentTo(before);
        (await Start()).WithdrawnFrom.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProofIsLost_LiftsTheStartAndOwesItsDatesOnlyWithTheSettingOn(bool acts)
    {
        await Seed();
        Row(DbContext, Table.DailyShortVolume, _active.Id, InSpan, 7);
        await Save();
        await Run(acts: true, times: 2);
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

        await Run(acts);

        var start = await Start();
        start.StartsOn.Should().BeNull();
        start.Unresolved.Should().Be(CompanySymbolUnresolvedReason.NoProvenNumber);
        start.OwedBefore.Should().Be(acts ? null : StartsOn);
        var owed = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .Where(row => row.EquityListingId == _active.Id && row.SourceTicker == Ticker)
            .ToListAsync();
        if (!acts)
        {
            owed.Should().BeEmpty("nothing is reopened with the setting off");
            await Run(acts: true);
            owed = await DbContext
                .Set<FinraListingCoverage>()
                .AsNoTracking()
                .Where(row => row.EquityListingId == _active.Id && row.SourceTicker == Ticker)
                .ToListAsync();
        }
        var daily = owed.Single(row => row.Dataset == ShortVolumeImportService.Dataset);
        daily.OwedFrom.Should().Be(InSpan);
        daily.OwedThrough.Should().Be(StartsOn.AddDays(-1));
        (await Rows(Table.DailyShortVolume))
            .Should()
            .Equal([(_closed.Id, Ticker, InSpan, 7L)], "a moved row stays where it is");
    }

    [Fact]
    public async Task TheSymbolIsNoLongerReused_RemovesTheFinding()
    {
        await Seed();
        Row(DbContext, Table.DailyShortVolume, _active.Id, InSpan, 7);
        await Save();
        await Run(acts: false);
        await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _closed.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Ticker, "NEWCQ"));

        await Run(acts: false);

        (await Start()).Should().BeNull();
        (await DbContext.Set<EquityListingCompanySymbolRows>().CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task TheHolderRetires_ItsActingStartWaitsUnchanged()
    {
        await Seed();
        Row(DbContext, Table.DailyShortVolume, _active.Id, InSpan, 7);
        await Save();
        await Run(acts: true, times: 2);
        await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _active.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Active, false));

        await Run(acts: true);

        var start = await Start();
        start.StartsOn.Should().Be(StartsOn);
        start.OwedBefore.Should().Be(StartsOn);
        (await DbContext.Set<FinraListingCoverage>().CountAsync()).Should().Be(0);
    }

    // The closed company stated the ticker on its cover pages, which lets another rule withdraw the rows.
    [Fact]
    public async Task CoverPageStart_WithdrawsNothingThatCanStillMove()
    {
        await Seed();
        DbContext.Add(
            new EquityListingSymbolStart
            {
                EquityListingId = _active.Id,
                Ticker = Ticker,
                StartsOn = HeldFrom,
                EarlierHolderFrom = FirstSettledOn,
                EarlierHolderThrough = LastSettledOn,
                WithdrawnFrom = FirstSettledOn,
                EvidenceSource = ListingSymbolStartService.EvidenceSource,
            }
        );
        DbContext.Add(
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = await DbContext
                    .Set<EquityListing>()
                    .Where(listing => listing.Id == _closed.Id)
                    .Select(listing => listing.Security.EquityIssuerId)
                    .SingleAsync(),
                Ticker = Ticker,
                FiledDate = new DateOnly(2019, 8, 1),
                SourceDocumentId = Guid.NewGuid(),
                AccessionNumber = "0000980002-19-000001",
            }
        );
        Row(DbContext, Table.DailyShortVolume, _active.Id, InSpan, 7);
        Row(DbContext, Table.DailyShortVolume, _active.Id, OwnDate, 12);
        await Save();

        await Run(acts: true);
        await RefreshCoverPageStarts();
        (await Rows(Table.DailyShortVolume))
            .Should()
            .HaveCount(2, "the start is not confirmed, so its rows have yet to move");

        await Run(acts: true);
        await RefreshCoverPageStarts();

        (await Rows(Table.DailyShortVolume))
            .Should()
            .BeEquivalentTo([(_closed.Id, Ticker, InSpan, 7L), (_active.Id, Ticker, OwnDate, 12L)]);
    }

    private async Task RefreshCoverPageStarts()
    {
        await using var db = Fixture.CreateDbContext();
        await FundSymbolSeed
            .SymbolStarts(db, acts: false, companiesAct: true)
            .Refresh(CancellationToken.None);
    }

    [Fact]
    public async Task TheArchiveSweepWritesASpanMeanwhile_WaitsUntilTheRowsMoved()
    {
        await Seed();
        Row(DbContext, Table.DailyShortVolume, _active.Id, InSpan, 7);
        await Save();
        await Run(acts: true);
        var settledOn = DateOnly.FromDateTime(
            FailsArchive.FrontierOf(
                FailsArchive
                    .GetFileNames(FailsArchive.OldestFileDate)
                    .First(FailsArchive.IsRecentFile)
            )
        );
        var sweep = Task.CompletedTask;
        var heldBack = false;
        var before = new FundImports.BeforeCommand(
            sql => sql.StartsWith("UPDATE \"DailyShortVolume\""),
            async () =>
            {
                sweep = Task.Run(() =>
                    FundImports
                        .Fails(
                            Fixture,
                            FundImports.Worker(false, settledOn),
                            [new(settledOn, ClosedCusip, Ticker)]
                        )
                        .BackfillListedCusipSettlementDates(CancellationToken.None)
                );
                heldBack = await FundImports.IsHeldBack(Fixture, sweep);
            }
        );

        await using (var db = Fixture.CreateDbContext(builder => builder.AddInterceptors(before)))
            await Service(db, acts: true).Refresh(CancellationToken.None);
        await sweep;

        before.Ran.Should().BeTrue();
        heldBack.Should().BeTrue("the proof of a move holds until the move commits");
        (await Rows(Table.DailyShortVolume)).Should().Equal((_closed.Id, Ticker, InSpan, 7L));
    }
}
