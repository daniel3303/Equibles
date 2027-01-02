using System.Data.Common;
using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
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

    private sealed record Range(
        CompanySymbolRowOutcome Outcome,
        Guid? Closed,
        DateOnly First,
        DateOnly Last,
        int Count
    );

    private static Range One(
        CompanySymbolRowOutcome outcome,
        DateOnly date,
        EquityListing closed = null
    ) => new(outcome, closed?.Id, date, date, 1);

    private async Task<List<Range>> Preview(Table table)
    {
        var dataset = table switch
        {
            Table.DailyShortVolume => CompanySymbolDataset.DailyShortVolume,
            Table.ShortInterest => CompanySymbolDataset.ShortInterest,
            Table.OffExchangeVolume => CompanySymbolDataset.OffExchangeVolume,
            _ => CompanySymbolDataset.FailsToDeliver,
        };
        return await DbContext
            .Set<EquityListingCompanySymbolRows>()
            .Where(row => row.EquityListingId == _active.Id && row.Dataset == dataset)
            .Select(row => new Range(
                row.Outcome,
                row.ClosedEquityListingId,
                row.FirstOn,
                row.LastOn,
                row.RowCount
            ))
            .ToListAsync();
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
        start.FirstOwnDay.Should().Be(HeldFrom);
        start.QuestionedBefore.Should().Be(StartsOn);
        start.ConfirmedAt.Should().NotBeNull();
        start.OwedBefore.Should().BeNull();
        start.WithdrawnFrom.Should().BeNull();
        start.MovedRows.Should().Be(0);
        foreach (var table in Enum.GetValues<Table>())
            (await Preview(table))
                .Should()
                .BeEquivalentTo([
                    One(CompanySymbolRowOutcome.Moves, InSpan, _closed),
                    One(CompanySymbolRowOutcome.IdenticalDuplicate, InSpan.AddDays(7), _closed),
                    One(CompanySymbolRowOutcome.ConflictingDuplicate, InSpan.AddDays(14), _closed),
                    One(CompanySymbolRowOutcome.NoNumber, BeforeSpan),
                ]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettingOff_ARepeatedRun_WritesNothing(bool resolved)
    {
        await Seed(closedCusip: resolved ? ClosedCusip : "900000208");
        foreach (var table in Enum.GetValues<Table>())
            SeedOneRowOfEachKind(table);
        await Save();
        // The second run confirms a start the first one found.
        await Run(acts: false, times: 2);
        (await Start()).StartsOn.HasValue.Should().Be(resolved);
        var before = await Findings(DbContext);

        await Run(acts: false);

        (await Findings(DbContext)).Should().Be(before);

        Row(DbContext, Table.DailyShortVolume, _active.Id, InSpan.AddDays(1));
        await Save();
        await Run(acts: false);

        (await Findings(DbContext)).Should().NotBe(before, "a new row is listed");
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    private async Task<int> StatementsOfARun()
    {
        var counter = new CommandCounter();
        await using var db = Fixture.CreateDbContext(builder => builder.AddInterceptors(counter));
        await Service(db, acts: false).Refresh(CancellationToken.None);
        return counter.Count;
    }

    [Fact]
    public async Task SettingOff_MoreListings_TakeNoMoreStatements()
    {
        await Seed();
        SeedOneRowOfEachKind(Table.DailyShortVolume);
        await Save();
        await Run(acts: false, times: 2);
        var forOne = await StatementsOfARun();
        for (var each = 0; each < 3; each++)
        {
            var ticker = "MORE" + (char)('A' + each);
            var closed = Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "000098100" + each,
                Ticker: ticker,
                Name: "Sample Closed " + ticker,
                Active: false,
                DelistedOn: DelistedOn,
                Cusip: $"20000{each}10{each}"
            );
            var active = Equibles.TestSupport.EquityIssuerSeed.Create(
                Cik: "000098200" + each,
                Ticker: ticker,
                Name: "Sample New " + ticker
            );
            DbContext.AddRange(closed, active);
            DbContext.Add(
                new FailToDeliverCusipSpan
                {
                    Cusip = $"20000{each}10{each}",
                    Symbol = ticker,
                    FirstSettledOn = FirstSettledOn,
                    LastSettledOn = LastSettledOn,
                }
            );
            foreach (var table in Enum.GetValues<Table>())
                Row(DbContext, table, active.Presentation.Listing.Id, InSpan, 7, ticker);
        }
        await Save();
        await Run(acts: false, times: 2);
        (await DbContext.Set<EquityListingCompanySymbolStart>().CountAsync()).Should().Be(4);

        (await StatementsOfARun()).Should().Be(forOne);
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
        (await Preview(table)).Should().Equal(One(CompanySymbolRowOutcome.NoNumber, BeforeSpan));

        var after = await EveryOtherTable(DbContext);
        await Run(acts: true);

        (await EveryOtherTable(DbContext)).Should().Equal(after, "a repeated pass has no work");
        (await Start())
            .Should()
            .BeEquivalentTo(
                acted,
                options => options.Excluding(row => row.Listing).Excluding(row => row.ClosedListing)
            );
    }

    // Delisted on 31 January; its number fails on until 31 May; the new company trades from 1 March and
    // first fails on 1 July, or never. Every date below is a Monday.
    [Theory]
    [InlineData(Table.DailyShortVolume, true)]
    [InlineData(Table.DailyShortVolume, false)]
    [InlineData(Table.ShortInterest, true)]
    [InlineData(Table.ShortInterest, false)]
    [InlineData(Table.OffExchangeVolume, true)]
    [InlineData(Table.OffExchangeVolume, false)]
    public async Task OldNumberFailsOnWhileTheNewCompanyTrades_ItsOwnRowsNeverMove(
        Table table,
        bool ownNumberSettled
    )
    {
        _active = ActiveCompany(DbContext);
        _closed = ClosedCompany(DbContext, new(2021, 1, 31));
        Settled(DbContext, ClosedCusip, FirstSettledOn, new(2021, 5, 31));
        if (ownNumberSettled)
            Settled(DbContext, ActiveCusip, new(2021, 7, 1), new(2024, 5, 1));
        Price(DbContext, _active.Id, new(2021, 3, 1));
        Price(DbContext, _active.Id, new(2021, 3, 2));
        FundSymbolSeed.ArchiveRead(DbContext);
        DateOnly proven = new(2021, 1, 25);
        DateOnly unresolved = new(2021, 2, 8);
        DateOnly[] own = [new(2021, 3, 1), new(2021, 4, 12), new(2021, 5, 24), new(2021, 6, 7)];
        foreach (var date in own.Concat([proven, unresolved]))
            Row(DbContext, table, _active.Id, date, 7);
        await Save();

        await Run(acts: false);
        var preview = await Preview(table);
        await Run(acts: true, times: 2);

        preview
            .Should()
            .BeEquivalentTo([
                One(CompanySymbolRowOutcome.Moves, proven, _closed),
                One(CompanySymbolRowOutcome.AfterDelisting, unresolved),
            ]);
        var start = await Start();
        start.StartsOn.Should().Be(new DateOnly(2021, 3, 1));
        start.FirstOwnDay.Should().Be(new DateOnly(2021, 3, 1));
        (await Rows(table))
            .Should()
            .BeEquivalentTo([
                (_closed.Id, Ticker, proven, 7L),
                (_active.Id, Ticker, unresolved, 7L),
                .. own.Select(date => (_active.Id, Ticker, date, 7L)),
            ]);
        (await Preview(table))
            .Should()
            .Equal(One(CompanySymbolRowOutcome.AfterDelisting, unresolved));
    }

    [Fact]
    public async Task TheNewCompanyTradedBeforeTheDelisting_IsListedAndUntouched()
    {
        await Seed();
        Price(DbContext, _active.Id, DelistedOn);

        await NothingMoves(CompanySymbolUnresolvedReason.Overlap);

        (await Start()).FirstOwnDay.Should().Be(DelistedOn);
    }

    // The price feed can reach back later: what it shows then counts.
    [Fact]
    public async Task AnEarlierPriceArrives_MovesTheStartOrLiftsIt()
    {
        await Seed();
        await Run(acts: true, times: 2);
        (await Start()).OwedBefore.Should().Be(StartsOn);

        Price(DbContext, _active.Id, DelistedOn);
        await Save();
        await Run(acts: true);

        var start = await Start();
        start.StartsOn.Should().BeNull();
        start.Unresolved.Should().Be(CompanySymbolUnresolvedReason.Overlap);
        start.OwedBefore.Should().BeNull();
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
            .Equal(One(CompanySymbolRowOutcome.NoStart, InSpan));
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
                .Equal(One(CompanySymbolRowOutcome.UnknownNumber, InSpan));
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
        (await Preview(table)).Should().Equal(One(CompanySymbolRowOutcome.SeveralNumbers, InSpan));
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
            .Equal(One(CompanySymbolRowOutcome.PartOfWeek, cut));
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
            .Equal(One(CompanySymbolRowOutcome.OtherWriter, InSpan));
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

    // The second pass starts while the first is moving the rows, and has to wait for it to commit.
    [Fact]
    public async Task TwoPassesAtOnce_MoveTheRowsOnce()
    {
        await Seed();
        SeedOneRowOfEachKind(Table.DailyShortVolume);
        await Save();
        await Run(acts: true);
        var second = Task.CompletedTask;
        var heldBack = false;
        var before = new FundImports.BeforeCommand(
            sql => sql.StartsWith("UPDATE \"DailyShortVolume\""),
            async () =>
            {
                second = Task.Run(() => Run(acts: true));
                heldBack = await FundImports.IsHeldBack(Fixture, second);
            }
        );

        await using (var db = Fixture.CreateDbContext(builder => builder.AddInterceptors(before)))
            await Service(db, acts: true).Refresh(CancellationToken.None);
        await second;

        before.Ran.Should().BeTrue();
        heldBack.Should().BeTrue();
        var start = await Start();
        start.MovedRows.Should().Be(1);
        start.IdenticalDuplicates.Should().Be(1);
        start.ConflictingDuplicates.Should().Be(1);
        (await Rows(Table.DailyShortVolume))
            .Where(row => row.Listing == _closed.Id)
            .Should()
            .BeEquivalentTo([
                (_closed.Id, Ticker, InSpan, 7L),
                (_closed.Id, Ticker, InSpan.AddDays(7), 8L),
                (_closed.Id, Ticker, InSpan.AddDays(14), 90L),
            ]);
    }

    [Fact]
    public async Task CheckDaily_RunsOnceADayAcrossWorkersAndRecordsIt()
    {
        await Seed();
        var now = new DateTimeOffset(2025, 3, 12, 9, 0, 0, TimeSpan.Zero);
        async Task<int?> Check(DateTimeOffset at)
        {
            var clock = Substitute.For<TimeProvider>();
            clock.GetUtcNow().Returns(at);
            await using var db = Fixture.CreateDbContext();
            return await Service(db, acts: false, clock).CheckDaily(CancellationToken.None);
        }

        var both = await Task.WhenAll(Check(now), Check(now));

        both.Should().BeEquivalentTo(new int?[] { 1, null });
        (await Check(now.AddHours(14))).Should().BeNull();
        (await Check(now.AddHours(15))).Should().Be(1);
        var checks = await DbContext
            .Set<CompanySymbolCheck>()
            .AsNoTracking()
            .OrderBy(check => check.CheckedOn)
            .ToListAsync();
        checks
            .Select(check => check.CheckedOn)
            .Should()
            .Equal(new DateOnly(2025, 3, 12), new DateOnly(2025, 3, 13));
        checks.Should().OnlyContain(check => check.Listings == 1 && check.FinishedAt != null);
    }
}
