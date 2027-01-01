using Equibles.CommonStocks.Data.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static Equibles.IntegrationTests.Finra.FundSymbolSeed;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// The dates a fund start owes back once it changes, is contradicted or goes: exactly which daily and
/// weekly files, and from where the fails archive, are read again.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ReusedFundSymbolReturnTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const int Grace = 30;

    // The only row the first start withdraws, that start, two earlier ones and a later one.
    private static readonly DateOnly WithdrawnOn = new(2019, 6, 3);
    private static readonly DateOnly First = new(2024, 5, 4);
    private static readonly DateOnly Earlier = new(2023, 1, 1);
    private static readonly DateOnly Earliest = new(2022, 1, 1);
    private static readonly DateOnly Later = new(2024, 5, 14);

    // Where a number contradicting the first, the earlier or the later start returns dates from; it
    // first settled the grace after that, before the start it contradicts.
    private static readonly DateOnly FirstContradictedFrom = new(2024, 3, 1);
    private static readonly DateOnly EarlierContradictedFrom = new(2022, 11, 15);
    private static readonly DateOnly LaterContradictedFrom = new(2024, 4, 8);

    // Both sides of every bound, for a daily file and for a week, which counts from its last day.
    private static readonly List<DateOnly> ReadDates = new[]
    {
        WithdrawnOn,
        First,
        Earlier,
        Earliest,
        Later,
        FirstContradictedFrom,
        EarlierContradictedFrom,
        LaterContradictedFrom,
    }
        .SelectMany(date => new[] { date.AddDays(-7), date.AddDays(-6), date.AddDays(-1), date })
        .Distinct()
        .Order()
        .ToList();

    private EquityListing _fund;

    // A start that guards the imports, and withdrew one row unless there was none.
    private async Task SeedActedStart(bool withRow = true)
    {
        _fund = Fund(DbContext, First.AddDays(Grace));
        ArchiveRead(DbContext);
        if (withRow)
            Row(DbContext, Table.DailyShortVolume, _fund.Id, WithdrawnOn);
        await Save();
        await Run();
        await Run();
        await ReadEverything();
    }

    private async Task Save()
    {
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private async Task Run(bool acts = true)
    {
        await using var db = Fixture.CreateDbContext();
        await Service(db, acts).Refresh(CancellationToken.None);
    }

    private Task<EquityListingFundSymbolStart> Start() =>
        DbContext.Set<EquityListingFundSymbolStart>().AsNoTracking().SingleOrDefaultAsync();

    private async Task MoveStart(DateOnly startsOn)
    {
        await DbContext.Set<EquityDailyStockPrice>().ExecuteDeleteAsync();
        Price(DbContext, _fund.Id, startsOn.AddDays(Grace));
        await Save();
    }

    private async Task Contradict(DateOnly returnedFrom, DateOnly startsOn, string cusip)
    {
        returnedFrom.AddDays(Grace).Should().BeBefore(startsOn, "only a crossing span contradicts");
        Settled(DbContext, returnedFrom.AddDays(Grace), startsOn, cusip);
        await Save();
    }

    private Task Lift() =>
        DbContext
            .Set<EquityListing>()
            .Where(listing => listing.Id == _fund.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.IsReferenceListed, false));

    // As the imports leave it once they have read every reopened file.
    private async Task ReadEverything()
    {
        await DbContext.Set<FinraImportPartition>().ExecuteDeleteAsync();
        await DbContext.Set<FinraListingCoverage>().ExecuteDeleteAsync();
        await DbContext
            .Set<BackfillState>()
            .Where(state => state.Name.StartsWith("Ftd.SkippedTicker:"))
            .ExecuteDeleteAsync();
        foreach (
            var dataset in new[]
            {
                ShortVolumeImportService.Dataset,
                OffExchangeVolumeImportService.Dataset,
            }
        )
        foreach (var date in ReadDates)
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
        await Save();
    }

    private async Task<List<DateOnly>> ReopenedWholeUniverse(string dataset) =>
        ReadDates
            .Except(
                await DbContext
                    .Set<FinraImportPartition>()
                    .Where(row =>
                        row.Dataset == dataset && row.ScopeKey == FinraImportScope.WholeUniverseKey
                    )
                    .Select(row => row.PartitionDate)
                    .ToListAsync()
            )
            .ToList();

    private async Task<List<DateOnly>> ReopenedFiltered(string dataset) =>
        ReadDates
            .Except(
                await DbContext
                    .Set<FinraImportPartition>()
                    .Where(row =>
                        row.Dataset == dataset
                        && row.ScopeKey == FinraImportScope.ListingFilterPrefix + "test"
                    )
                    .Select(row => row.PartitionDate)
                    .ToListAsync()
            )
            .ToList();

    private async Task NothingReopened()
    {
        (await ReopenedWholeUniverse(ShortVolumeImportService.Dataset)).Should().BeEmpty();
        (await ReopenedWholeUniverse(OffExchangeVolumeImportService.Dataset)).Should().BeEmpty();
        (await ReopenedFiltered(ShortVolumeImportService.Dataset)).Should().BeEmpty();
        (await ReopenedFiltered(OffExchangeVolumeImportService.Dataset)).Should().BeEmpty();
        (
            await DbContext
                .Set<FinraListingCoverage>()
                .AnyAsync(row => row.OwedFrom != null || row.OwedThrough != null)
        )
            .Should()
            .BeFalse();
        (await FailsReplayFrom()).Should().BeEmpty();
    }

    // Exactly [from, before) is owed on FinraListingCoverage and reopened for filtered scopes;
    // whole-universe markers stay intact; everything is then reset once more.
    private async Task ReopenedOnly(DateOnly from, DateOnly before)
    {
        (await ReopenedWholeUniverse(ShortVolumeImportService.Dataset))
            .Should()
            .BeEmpty("whole-universe daily markers are never deleted");
        (await ReopenedWholeUniverse(OffExchangeVolumeImportService.Dataset))
            .Should()
            .BeEmpty("whole-universe weekly markers are never deleted");
        (await ReopenedFiltered(ShortVolumeImportService.Dataset))
            .Should()
            .Equal(ReadDates.Where(date => date >= from && date < before));
        (await ReopenedFiltered(OffExchangeVolumeImportService.Dataset))
            .Should()
            .Equal(ReadDates.Where(date => date >= from.AddDays(-6) && date < before));
        var coverage = await DbContext
            .Set<FinraListingCoverage>()
            .AsNoTracking()
            .Where(row => row.EquityListingId == _fund.Id && row.SourceTicker == Ticker)
            .ToDictionaryAsync(row => row.Dataset);
        coverage[ShortVolumeImportService.Dataset].OwedFrom.Should().Be(from);
        coverage[ShortVolumeImportService.Dataset].OwedThrough.Should().Be(before.AddDays(-1));
        coverage[OffExchangeVolumeImportService.Dataset].OwedFrom.Should().Be(from.AddDays(-6));
        coverage[OffExchangeVolumeImportService.Dataset]
            .OwedThrough.Should()
            .Be(before.AddDays(-1));
        (await FailsReplayFrom())
            .Should()
            .Equal(new DateTime(from.Year, from.Month, 1, 0, 0, 0, DateTimeKind.Utc));
        await ReadEverything();
    }

    private Task<List<DateTime?>> FailsReplayFrom() =>
        DbContext
            .Set<BackfillState>()
            .Where(state => state.Name == "Ftd.SkippedTicker:" + Ticker)
            .Select(state => state.Floor)
            .ToListAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActedStartChangesAndLiftsUnconfirmed_ReturnsWhatTheOldOneWithdrew(
        bool earlier
    )
    {
        await SeedActedStart();
        await MoveStart(earlier ? Earlier : Later);
        await Run();
        if (earlier)
            await ReopenedOnly(Earlier, First);
        else
            await NothingReopened();

        await Lift();
        await Run();

        await ReopenedOnly(WithdrawnOn, earlier ? Earlier : First);
        (await Start()).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActedStartChangesToAContradictedOne_ReturnsTheContradictedDates(bool earlier)
    {
        var startsOn = earlier ? Earlier : Later;
        var from = earlier ? EarlierContradictedFrom : LaterContradictedFrom;
        await SeedActedStart();
        await MoveStart(startsOn);
        await Contradict(from, startsOn, "987654109");
        await Run();
        if (earlier)
            await ReopenedOnly(Earlier, First);
        else
            await NothingReopened();

        await Run();
        await ReopenedOnly(from, earlier ? Earlier : First);
        await Run();
        await NothingReopened();

        await Lift();
        await Run();
        await ReopenedOnly(WithdrawnOn, from);
    }

    [Fact]
    public async Task ActedStartMovesEarlierTwiceUnconfirmed_ReturnsEachStretchOnce()
    {
        await SeedActedStart();
        await MoveStart(Earlier);
        await Run();
        await ReopenedOnly(Earlier, First);

        await MoveStart(Earliest);
        await Run();
        await ReopenedOnly(Earliest, Earlier);

        await Run();
        await NothingReopened();
        await Lift();
        await Run();
        await ReopenedOnly(WithdrawnOn, Earliest);
    }

    [Fact]
    public async Task ActedStartMovesLater_OwesTheFurtherDatesOnlyOnceConfirmed()
    {
        await SeedActedStart();
        await MoveStart(Later);
        await Run();
        (await Start()).OwedBefore.Should().Be(First, "an unconfirmed start refuses no date");
        await Run();
        (await Start()).OwedBefore.Should().Be(Later);
        await NothingReopened();

        await MoveStart(Earlier);
        await Run();

        await ReopenedOnly(Earlier, Later);
    }

    [Fact]
    public async Task ContradictedStart_IsContradictedFurther_ReturnsOnlyTheFurtherDates()
    {
        await SeedActedStart();
        await Contradict(FirstContradictedFrom, First, "987654109");
        await Run();
        await ReopenedOnly(FirstContradictedFrom, First);
        await Run();
        await NothingReopened();

        await Contradict(EarlierContradictedFrom, First, "876543218");
        await Run();
        await ReopenedOnly(EarlierContradictedFrom, FirstContradictedFrom);

        // Another first price ends the contradiction, and the start guards again.
        await MoveStart(Earliest);
        await Run();
        await ReopenedOnly(Earliest, EarlierContradictedFrom);
        await Run();
        await NothingReopened();
        (await Start()).OwedBefore.Should().Be(Earliest);
    }

    [Fact]
    public async Task StartThatOnlyGuarded_ReturnsDatesWhenItMovesButNotWhenItLifts()
    {
        await SeedActedStart(withRow: false);
        await MoveStart(Earlier);
        await Run();
        await ReopenedOnly(Earlier, First);

        await Lift();
        await Run();

        await NothingReopened();
        (await Start()).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartThatNeverActed_ReturnsNothing(bool lifts)
    {
        _fund = Fund(DbContext, First.AddDays(Grace));
        ArchiveRead(DbContext);
        await Save();
        await Run(acts: false);
        await Run(acts: false);
        await ReadEverything();
        await MoveStart(Earlier);
        if (lifts)
            await Lift();

        await Run(acts: false);
        await Run();

        await NothingReopened();
        if (lifts)
            (await Start()).Should().BeNull();
        else
            (await Start()).OwedBefore.Should().Be(Earlier);
    }

    // Changed with the setting off, once or twice, and unchanged since when it is on again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActedStartChangesWhileOff_IsPaidOnResume(bool partlyReverts)
    {
        await SeedActedStart();
        if (partlyReverts)
        {
            await MoveStart(Earliest);
            await Run(acts: false);
            await Run(acts: false);
        }
        await MoveStart(Earlier);
        await Run(acts: false);
        await Run(acts: false);

        await NothingReopened();
        var changed = await Start();
        changed.StartsOn.Should().Be(Earlier);
        changed.ConfirmedAt.Should().NotBeNull();
        changed.OwedBefore.Should().Be(First);
        changed.WithdrawnFrom.Should().Be(WithdrawnOn);
        (await Acting()).Should().BeEmpty("nothing records the dates the new value would refuse");

        await Run();

        await ReopenedOnly(Earlier, First);
        (await Start()).OwedBefore.Should().Be(Earlier);
        (await Acting()).Should().HaveCount(1);
        await Run();
        await NothingReopened();
    }

    [Fact]
    public async Task ActedStartLiftsWhileOff_IsPaidOnResumeAndRefusesNothingBefore()
    {
        await SeedActedStart();
        await Lift();

        await Run(acts: false);
        await Run(acts: false);

        await NothingReopened();
        (await Start()).ConfirmedAt.Should().BeNull();
        (await Acting()).Should().BeEmpty();

        await Run();

        await ReopenedOnly(WithdrawnOn, First);
        (await Start()).Should().BeNull();
    }

    [Fact]
    public async Task StartThatOwesNothingLiftsWhileOff_GoesAtOnce()
    {
        await SeedActedStart(withRow: false);
        await Lift();

        await Run(acts: false);

        (await Start()).Should().BeNull();
        await NothingReopened();
    }

    private async Task<List<EquityListingFundSymbolStart>> Acting()
    {
        await using var db = Fixture.CreateDbContext();
        return await FundSymbolStarts.LoadActing(db, CancellationToken.None);
    }
}
