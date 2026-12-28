using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Equibles.IntegrationTests.Finra.FundSymbolSeed;

namespace Equibles.IntegrationTests.Finra;

/// <summary>What the pass reads stays true until it commits, against writers on other connections.</summary>
[Collection(ParadeDbCollection.Name)]
public class ReusedFundSymbolConcurrencyTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private static readonly DateOnly FirstTradedOn = new(2024, 6, 3);
    private static readonly DateOnly InSpan = new(2019, 6, 3);

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    [Fact]
    public async Task Refresh_TheArchiveSweepWritesASpanMeanwhile_WaitsUntilTheRowsMoved()
    {
        var fund = Fund(DbContext, FirstTradedOn);
        var earlier = EarlierCompany(DbContext);
        Settled(DbContext, new(2019, 3, 1), new(2020, 6, 30));
        ArchiveRead(DbContext);
        Row(DbContext, Table.DailyShortVolume, fund.Id, InSpan);
        await Save();
        await using (var db = Fixture.CreateDbContext())
            await Service(db).Refresh(CancellationToken.None);
        // The next file pairs the earlier company's number with the symbol after the fund's start,
        // which would contradict the start the pass is acting on.
        var settledOn = DateOnly.FromDateTime(
            FailsArchive.FrontierOf(
                FailsArchive
                    .GetFileNames(FailsArchive.OldestFileDate)
                    .First(FailsArchive.IsRecentFile)
            )
        );
        var sweep = Task.CompletedTask;
        var heldBack = false;
        DateOnly? lastSettledOnMeanwhile = null;
        var before = new FundImports.BeforeCommand(
            sql => sql.StartsWith("UPDATE \"DailyShortVolume\""),
            async () =>
            {
                sweep = Task.Run(() =>
                    FundImports
                        .Fails(
                            Fixture,
                            FundImports.Worker(true, settledOn),
                            [new(settledOn, EarlierCusip)]
                        )
                        .BackfillListedCusipSettlementDates(CancellationToken.None)
                );
                heldBack = await FundImports.IsHeldBack(Fixture, sweep);
                await using var other = Fixture.CreateDbContext();
                lastSettledOnMeanwhile = await other
                    .Set<FailToDeliverCusipSpan>()
                    .Select(span => (DateOnly?)span.LastSettledOn)
                    .SingleAsync();
            }
        );

        await using (
            var db = Fixture.CreateDbContext(builder => builder.AddInterceptors(before))
        )
            await Service(db).Refresh(CancellationToken.None);
        await sweep;

        before.Ran.Should().BeTrue();
        heldBack.Should().BeTrue();
        lastSettledOnMeanwhile
            .Should()
            .Be(new DateOnly(2020, 6, 30), "the proof of a move holds until the move commits");
        (await Rows(DbContext, Table.DailyShortVolume))
            .Select(row => row.Listing)
            .Should()
            .Equal(earlier.Id);
        (await DbContext.Set<FailToDeliverCusipSpan>().AsNoTracking().SingleAsync())
            .LastSettledOn.Should()
            .Be(settledOn);
    }

    [Fact]
    public async Task Refresh_TheDirectoryChangesMeanwhile_RecordsNoStartForAFundThatWent()
    {
        var fund = Fund(DbContext, FirstTradedOn);
        await Save();
        await using var writer = Fixture.CreateDbContext();
        await using var transaction = await new EquityIssuerRepository(
            writer
        ).BeginDirectoryIdentityWrite();
        await writer
            .Set<EquityListing>()
            .Where(listing => listing.Id == fund.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.IsReferenceListed, false));

        var refresh = Task.Run(async () =>
        {
            await using var db = Fixture.CreateDbContext();
            await Service(db).Refresh(CancellationToken.None);
        });
        var heldBack = await FundImports.IsHeldBack(Fixture, refresh);
        await transaction.CommitAsync();
        await refresh;

        heldBack.Should().BeTrue();
        (await DbContext.Set<EquityListingFundSymbolStart>().AnyAsync()).Should().BeFalse();
    }
}
