using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.IntegrationTests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;
using static Equibles.IntegrationTests.Finra.FundSymbolSeed;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// A row moves only to a listing that would keep it: the earlier company's own starts decide, and an
/// undecided one leaves the row where it is.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReusedFundSymbolDestinationTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    // The earlier company's number first settled two weeks after its own listing's start, so the grace
    // before that span reaches dates its listing refuses.
    private static readonly DateOnly SpanFrom = new(2019, 3, 1);
    private static readonly DateOnly TargetStartsOn = new(2019, 2, 15);
    private static readonly DateOnly TargetFirstTradedOn = new(2019, 3, 17);

    private EquityListing _fund;
    private EquityListing _earlier;

    public static TheoryData<Table, int> Tables =>
        new()
        {
            { Table.DailyShortVolume, 1 },
            { Table.ShortInterest, 1 },
            { Table.OffExchangeVolume, 7 },
            { Table.FailToDeliver, 1 },
        };

    private async Task Seed(DateOnly? spanFrom = null)
    {
        _fund = Fund(DbContext, new DateOnly(2024, 6, 3));
        _earlier = EarlierCompany(DbContext);
        Settled(DbContext, spanFrom ?? SpanFrom, new(2020, 6, 30));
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

    private async Task RefreshSymbolStarts()
    {
        await using var db = Fixture.CreateDbContext();
        await SymbolStarts(db).Refresh(CancellationToken.None);
    }

    // The earlier company's retired listing is a fund's too.
    private async Task MakeTheTargetAFund()
    {
        await DbContext
            .Set<EquityIssuer>()
            .IgnoreAutoIncludes()
            .Where(issuer => issuer.Name == "Sample Earlier Co")
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.EntityType, "investment"));
        await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _earlier.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.IsReferenceListed, true)
                    .SetProperty(row => row.PriceHistoryBackfilled, true)
            );
        Price(DbContext, _earlier.Id, TargetFirstTradedOn);
        await Save();
    }

    // One row the target's start refuses and one it admits, by their last days.
    private async Task SeedRows(Table table, int daysCovered)
    {
        Row(DbContext, table, _fund.Id, TargetStartsOn.AddDays(-daysCovered), 7);
        Row(DbContext, table, _fund.Id, TargetStartsOn.AddDays(1 - daysCovered), 8);
        await Save();
    }

    private Task<EquityListingFundSymbolStart> Start() =>
        DbContext
            .Set<EquityListingFundSymbolStart>()
            .AsNoTracking()
            .SingleAsync(row => row.EquityListingId == _fund.Id);

    private async Task<List<(Guid, long)>> Stored(Table table) =>
        (await Rows(DbContext, table)).Select(row => (row.Listing, row.Figure)).ToList();

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Refresh_TheTargetsOwnFundStartRefusesARow_WithdrawsItAndMovesTheRest(
        Table table,
        int daysCovered
    )
    {
        await Seed();
        await MakeTheTargetAFund();
        await SeedRows(table, daysCovered);
        await Run(acts: false);
        var logger = Substitute.For<ILogger<ReusedFundSymbolService>>();
        await using (var db = Fixture.CreateDbContext())
            await Service(db, acts: false, logger).Refresh(CancellationToken.None);
        logger
            .ReceivedCalls()
            .Select(call => call.GetArguments().ElementAtOrDefault(2)?.ToString() ?? "")
            .Should()
            .Contain(line =>
                line.Contains("(would do)") && line.Contains("2 early rows, 1 moved, 1 withdrawn")
            );

        await Run();

        (await Stored(table)).Should().Equal((_earlier.Id, 8L));
        var start = await Start();
        start.MovedRows.Should().Be(1);
        start.WithdrawnRows.Should().Be(1);
        var after = await Fingerprint(DbContext);
        await Run();
        (await Fingerprint(DbContext)).Should().Be(after);
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Refresh_TheTargetsFundStartIsNotConfirmed_LeavesTheRowsUntilItIs(
        Table table,
        int daysCovered
    )
    {
        await Seed();
        await SeedRows(table, daysCovered);
        await Run();
        await MakeTheTargetAFund();

        await Run();
        await RefreshSymbolStarts();

        (await Stored(table)).Should().BeEquivalentTo([(_fund.Id, 7L), (_fund.Id, 8L)]);
        (await Start()).WithdrawnFrom.Should().BeNull();

        await Run();
        (await Stored(table)).Should().Equal((_earlier.Id, 8L));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Refresh_TheTargetChangesOrStopsBeingAFundDuringThePass_LeavesTheRows(
        bool changes
    )
    {
        await Seed();
        await MakeTheTargetAFund();
        await SeedRows(Table.DailyShortVolume, 1);
        await Run();
        var before = new FundImports.BeforeCommand(
            sql => sql.Contains("pg_advisory_xact_lock(1163282519, 7456)"),
            async () =>
            {
                await using var db = Fixture.CreateDbContext();
                if (changes)
                    Price(db, _earlier.Id, TargetFirstTradedOn.AddDays(-5));
                else
                    await db.Set<EquityListing>()
                        .Where(listing => listing.Id == _earlier.Id)
                        .ExecuteUpdateAsync(set =>
                            set.SetProperty(row => row.IsReferenceListed, false)
                        );
                await db.SaveChangesAsync();
            }
        );

        await using (var db = Fixture.CreateDbContext(builder => builder.AddInterceptors(before)))
            await Service(db).Refresh(CancellationToken.None);

        before.Ran.Should().BeTrue();
        (await Stored(Table.DailyShortVolume))
            .Should()
            .BeEquivalentTo([(_fund.Id, 7L), (_fund.Id, 8L)]);
    }

    [Fact]
    public async Task Refresh_TheTargetsFundStartIsContradicted_RefusesNothing()
    {
        await Seed(spanFrom: TargetStartsOn.AddDays(-5));
        await MakeTheTargetAFund();
        await SeedRows(Table.DailyShortVolume, 1);

        await Run(times: 3);

        (await Stored(Table.DailyShortVolume))
            .Should()
            .BeEquivalentTo([(_earlier.Id, 7L), (_earlier.Id, 8L)]);
    }

    private void CoverPageStart(DateOnly? withdrawnFrom) =>
        DbContext.Add(
            new EquityListingSymbolStart
            {
                EquityListingId = _earlier.Id,
                Ticker = Ticker,
                StartsOn = TargetStartsOn,
                EarlierHolderFrom = new DateOnly(2017, 1, 2),
                EarlierHolderThrough = new DateOnly(2017, 1, 13),
                WithdrawnFrom = withdrawnFrom,
                EvidenceSource = ListingSymbolStartService.EvidenceSource,
            }
        );

    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Refresh_TheTargetsCoverPageStartRefusesARow_WithdrawsIt(
        Table table,
        int daysCovered
    )
    {
        // A withdrawn start on a retired listing waits unchanged, so it holds.
        await Seed();
        CoverPageStart(new DateOnly(2017, 1, 2));
        await SeedRows(table, daysCovered);

        await Run(times: 2);

        (await Stored(table)).Should().Equal((_earlier.Id, 8L));
        (await Start()).WithdrawnRows.Should().Be(1);
    }

    [Fact]
    public async Task Refresh_TheTargetsCoverPageStartIsGoing_LeavesTheRowItRefusesUntilItWent()
    {
        // Nothing supports this start any more, and the next refresh of the symbol starts lifts it.
        await Seed();
        CoverPageStart(null);
        await SeedRows(Table.DailyShortVolume, 1);

        await Run(times: 2);

        (await Stored(Table.DailyShortVolume))
            .Should()
            .BeEquivalentTo([(_fund.Id, 7L), (_earlier.Id, 8L)]);
        (await Start()).WithdrawnFrom.Should().Be(TargetStartsOn);

        await RefreshSymbolStarts();
        await Run();

        (await Stored(Table.DailyShortVolume))
            .Should()
            .BeEquivalentTo([(_earlier.Id, 7L), (_earlier.Id, 8L)]);
    }

    [Fact]
    public async Task Refresh_ACoverPageStartIsAboutToBeRecordedOnTheTarget_WaitsUntilItHolds()
    {
        await Seed();
        await DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _earlier.Id)
            .ExecuteUpdateAsync(set =>
                set.SetProperty(row => row.Active, true)
                    .SetProperty(row => row.DelistedOn, (DateOnly?)null)
            );
        var third = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000970020",
            Ticker: "THRD",
            Name: "Sample Third Co"
        );
        DbContext.Add(third);
        DbContext.Add(
            new EquityIssuerTickerEvidence
            {
                EquityIssuerId = third.Id,
                Ticker = Ticker,
                FiledDate = new DateOnly(2017, 1, 10),
                SourceDocumentId = Guid.NewGuid(),
                AccessionNumber = "0000970020-17-000001",
            }
        );
        // The third company's run, then the target's own from 4 March 2019.
        Row(DbContext, Table.DailyShortVolume, _earlier.Id, new(2017, 1, 10), 1);
        Row(DbContext, Table.DailyShortVolume, _earlier.Id, new(2019, 3, 4), 2);
        Row(DbContext, Table.DailyShortVolume, _fund.Id, new(2019, 2, 10), 7);
        await Save();

        await Run(times: 2);
        await RefreshSymbolStarts();

        (await Stored(Table.DailyShortVolume))
            .Should()
            .BeEquivalentTo([(_earlier.Id, 1L), (_earlier.Id, 2L), (_fund.Id, 7L)]);

        await Run();
        (await Stored(Table.DailyShortVolume)).Should().NotContain((_fund.Id, 7L));
        (await Stored(Table.DailyShortVolume)).Should().NotContain((_earlier.Id, 7L));
    }
}
