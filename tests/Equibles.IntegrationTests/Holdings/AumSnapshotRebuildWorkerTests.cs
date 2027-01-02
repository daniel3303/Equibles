using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Data.Models.Taxonomies;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Contract: <see cref="AumSnapshotRebuildWorker"/> backfills every quarter
/// on first boot when the snapshot tables are empty, and on subsequent ticks
/// re-runs the rebuild as a safety net.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class AumSnapshotRebuildWorkerTests : IAsyncLifetime
{
    private readonly ParadeDbFixture _fixture;
    private readonly List<Equibles.Data.EquiblesFinancialDbContext> _contexts = [];

    public AumSnapshotRebuildWorkerTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => await _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var ctx in _contexts)
            ctx.Dispose();
        return Task.CompletedTask;
    }

    private Equibles.Data.EquiblesFinancialDbContext FreshContext()
    {
        var ctx = _fixture.CreateDbContext();
        _contexts.Add(ctx);
        return ctx;
    }

    private static readonly DateOnly Q3 = new(2024, 9, 30);
    private static readonly DateOnly Q4 = new(2024, 12, 31);

    private IServiceScopeFactory ScopeFactory(WorkerCycleGate gate = null)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var ctx = FreshContext();
                var scope = Substitute.For<IServiceScope>();
                var provider = Substitute.For<IServiceProvider>();
                provider.GetService(typeof(WorkerCycleGate)).Returns(gate);
                provider.GetService(typeof(Equibles.Data.EquiblesFinancialDbContext)).Returns(ctx);
                provider
                    .GetService(typeof(AumQuarterlySnapshotRepository))
                    .Returns(_ => new AumQuarterlySnapshotRepository(ctx));
                provider
                    .GetService(typeof(SectorQuarterlySnapshotRepository))
                    .Returns(_ => new SectorQuarterlySnapshotRepository(ctx));
                scope.ServiceProvider.Returns(provider);
                return scope;
            });
        return scopeFactory;
    }

    // BackgroundService subclass that collapses both delays so the test can
    // poke ExecuteAsync without waiting 5 minutes for the startup gate and
    // 24 hours for the next cycle.
    private sealed class InstantTickWorker : AumSnapshotRebuildWorker
    {
        public InstantTickWorker(
            IServiceScopeFactory scopeFactory,
            HoldingsAggregateRefreshService refreshService
        )
            : base(scopeFactory, refreshService, NullLogger<AumSnapshotRebuildWorker>.Instance) { }

        protected override TimeSpan StartupDelay => TimeSpan.Zero;
        protected override TimeSpan SleepInterval => TimeSpan.FromMilliseconds(1);
    }

    // The worker backfills on a 1ms loop, so snapshot rows land asynchronously
    // after StartAsync. Poll a fresh context until the expected state appears
    // rather than sleeping a fixed interval — the old 500ms wait flaked when the
    // backfill outlasted it on a slow host or a cold test container (#3780).
    private async Task WaitForSnapshots(
        Func<Equibles.Data.EquiblesFinancialDbContext, Task<bool>> ready
    )
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await using (var ctx = _fixture.CreateDbContext())
            {
                if (await ready(ctx))
                    return;
            }

            if (DateTime.UtcNow > deadline)
                return; // let the assertion report the shortfall with detail

            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task ExecuteAsync_EmptySnapshotsButHoldingsExist_BackfillsEveryQuarter()
    {
        await SeedTwoQuarters();

        using var gate = new WorkerCycleGate(
            Options.Create(new WorkerCycleGateOptions { MaxConcurrentCycles = 1 })
        );
        var scopeFactory = ScopeFactory(gate);
        var refreshService = new AdmissionRecordingRefreshService(scopeFactory, gate);
        var worker = new InstantTickWorker(scopeFactory, refreshService);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // Run one cycle: the backfill, then one safety-net pass.
        // StopAsync signals the worker's internal stopping token (cancelling
        // cts here doesn't reach it — it only governs the startup phase) and
        // awaits ExecuteAsync, so contexts created by the loop are guaranteed
        // to be idle by the time DisposeAsync disposes them.
        await worker.StartAsync(cts.Token);
        await WaitForSnapshots(async ctx =>
            await ctx.Set<AumQuarterlySnapshot>().CountAsync() >= 2
        );
        await worker.StopAsync(CancellationToken.None);

        await using var read = FreshContext();
        var snapshots = await read.Set<AumQuarterlySnapshot>()
            .OrderBy(s => s.ReportDate)
            .ToListAsync();

        snapshots.Should().HaveCount(2);
        snapshots[0].ReportDate.Should().Be(Q3);
        snapshots[0].TotalValue.Should().Be(100_000);
        snapshots[1].ReportDate.Should().Be(Q4);
        snapshots[1].TotalValue.Should().Be(200_000);
        refreshService.AvailableDuringRebuild.Should().Equal(false, false);
        gate.TryAcquire(out var released).Should().BeTrue();
        using var permit = released;
    }

    private sealed class AdmissionRecordingRefreshService(
        IServiceScopeFactory scopeFactory,
        WorkerCycleGate gate
    )
        : HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        )
    {
        public List<bool> AvailableDuringRebuild { get; } = [];

        protected override Task BeforeCombinedLaneRefresh(
            DateOnly reportDate,
            CancellationToken cancellationToken
        )
        {
            AvailableDuringRebuild.Add(gate.TryAcquire(out var permit));
            permit.Dispose();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ExecuteAsync_PartialSnapshotCoverage_BackfillsMissingQuarters()
    {
        // The realtime consumer can beat the worker to inserting a snapshot
        // row for the current quarter. The naive "snapshot table empty" gate
        // would skip the historical backfill in that case. With the coverage
        // check, the worker sees one snapshot covering two holding quarters
        // and runs the backfill anyway, picking up the missing quarter.
        await SeedTwoQuarters();
        await using (var seed = FreshContext())
        {
            seed.Add(
                new AumQuarterlySnapshot
                {
                    ReportDate = Q4,
                    TotalValue = 999_999_999, // sentinel — must get overwritten
                    FilerCount = 99,
                    PositionCount = 99,
                    StockCount = 99,
                    FilingCount = 99,
                }
            );
            await seed.SaveChangesAsync();
        }

        var scopeFactory = ScopeFactory();
        var refreshService = new HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        );
        var worker = new InstantTickWorker(scopeFactory, refreshService);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        // Wait for both quarters present AND the Q4 sentinel overwritten — the
        // upsert lands both in one backfill pass, so this is satisfied together.
        await WaitForSnapshots(async ctx =>
            await ctx.Set<AumQuarterlySnapshot>().CountAsync() >= 2
            && await ctx.Set<AumQuarterlySnapshot>()
                .AnyAsync(s => s.ReportDate == Q4 && s.TotalValue == 200_000)
        );
        await worker.StopAsync(CancellationToken.None);

        await using var read = FreshContext();
        var snapshots = await read.Set<AumQuarterlySnapshot>()
            .OrderBy(s => s.ReportDate)
            .ToListAsync();

        snapshots.Should().HaveCount(2);
        snapshots[0].ReportDate.Should().Be(Q3);
        snapshots[0].TotalValue.Should().Be(100_000);
        snapshots[1].ReportDate.Should().Be(Q4);
        snapshots[1]
            .TotalValue.Should()
            .Be(200_000, "the sentinel row must be overwritten by the rebuild");
    }

    [Fact]
    public async Task ExecuteAsync_HolderSnapshotsMissing_BackfillsDespiteFullAumCoverage()
    {
        // Deploy scenario for the holder snapshot table: AUM and activity
        // snapshots already cover every quarter, the newly-added holder table
        // is empty. The coverage gate must still trigger the full backfill —
        // the daily safety-net alone only reaches the 4 most recent quarters,
        // so without the gate the oldest quarter would never materialise.
        // Five quarters seeded so the oldest lies beyond the safety-net.
        var quarters = Enumerable
            .Range(0, 5)
            .Select(i => new DateOnly(2023, 12, 31).AddMonths(3 * i))
            .ToList();
        InstitutionalHolder holder;
        EquityIssuer aapl;
        await using (var seed = FreshContext())
        {
            var tech = new Sector { Name = "Technology" };
            seed.Add(tech);
            await seed.SaveChangesAsync();
            var industry = new Industry { Name = "Software", SectorId = tech.Id };
            seed.Add(industry);
            await seed.SaveChangesAsync();
            aapl = Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "AAPL",
                Name: "Apple",
                Cik: "C0000320193",
                IndustryId: industry.Id
            );
            seed.Add(aapl);
            holder = new InstitutionalHolder { Cik = "H001", Name = "Holder H001" };
            seed.Add(holder);
            await seed.SaveChangesAsync();
            foreach (var quarter in quarters)
            {
                seed.Add(MakeHolding(aapl, holder, quarter, 100_000, $"acc-{quarter}"));
                seed.Add(
                    new AumQuarterlySnapshot
                    {
                        ReportDate = quarter,
                        TotalValue = 100_000,
                        FilerCount = 1,
                        PositionCount = 1,
                        StockCount = 1,
                        FilingCount = 1,
                        RankedAt = DateTime.UtcNow,
                    }
                );
                seed.Add(
                    new StockQuarterlyActivity
                    {
                        EquityIssuerId = aapl.Id,
                        ReportDate = quarter,
                        CurrentShares = 1_000,
                        CurrentValue = 100_000,
                        CurrentFilerCount = 1,
                    }
                );
                seed.Add(
                    new StockQuarterlyListingActivity
                    {
                        EquityIssuerId = aapl.Id,
                        ReportDate = quarter,
                        PriceSeriesTicker = aapl.Presentation.Listing.Ticker,
                        CurrentShares = 1_000,
                        CurrentValue = 100_000,
                        CurrentFilerCount = 1,
                        HolderValueSquaredSum = 100_000d * 100_000,
                        TopOneValue = 100_000,
                        TopFiveValue = 100_000,
                        TopTenValue = 100_000,
                    }
                );
            }
            await seed.SaveChangesAsync();
        }

        var scopeFactory = ScopeFactory();
        var refreshService = new HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        );
        var worker = new InstantTickWorker(scopeFactory, refreshService);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        await WaitForSnapshots(async ctx =>
            await ctx.Set<HolderQuarterlySnapshot>()
                .CountAsync(s => s.InstitutionalHolderId == holder.Id) >= quarters.Count
        );
        await worker.StopAsync(CancellationToken.None);

        await using var read = FreshContext();
        var holderQuarters = await read.Set<HolderQuarterlySnapshot>()
            .Where(s => s.InstitutionalHolderId == holder.Id)
            .Select(s => s.ReportDate)
            .OrderBy(d => d)
            .ToListAsync();
        holderQuarters
            .Should()
            .Equal(quarters, "the backfill covers every quarter, not just the safety-net window");
    }

    // A deploy that introduces one of these tables finds every other family complete.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_ListingOrRankingSnapshotsMissing_BackfillsBeyondSafetyNetWindow(
        bool listingMissing
    )
    {
        var quarters = Enumerable
            .Range(0, 5)
            .Select(i => new DateOnly(2023, 12, 31).AddMonths(3 * i))
            .ToList();
        EquityIssuer stock;
        await using (var seed = FreshContext())
        {
            var sector = new Sector { Name = "Technology" };
            seed.Add(sector);
            await seed.SaveChangesAsync();
            var industry = new Industry { Name = "Software", SectorId = sector.Id };
            seed.Add(industry);
            await seed.SaveChangesAsync();
            stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "AAPL",
                Name: "Apple",
                Cik: "C0000320193",
                IndustryId: industry.Id
            );
            var holder = new InstitutionalHolder { Cik = "H001", Name = "Holder H001" };
            seed.AddRange(stock, holder);
            await seed.SaveChangesAsync();
            foreach (var quarter in quarters)
            {
                seed.Add(MakeHolding(stock, holder, quarter, 100_000, $"acc-{quarter}"));
                seed.AddRange(
                    new AumQuarterlySnapshot
                    {
                        ReportDate = quarter,
                        TotalValue = 100_000,
                        FilerCount = 1,
                        PositionCount = 1,
                        StockCount = 1,
                        FilingCount = 1,
                        RankedAt = listingMissing ? DateTime.UtcNow : null,
                    },
                    new StockQuarterlyActivity
                    {
                        EquityIssuerId = stock.Id,
                        ReportDate = quarter,
                        CurrentShares = 1_000,
                        CurrentValue = 100_000,
                        CurrentFilerCount = 1,
                    },
                    new HolderQuarterlySnapshot
                    {
                        InstitutionalHolderId = holder.Id,
                        ReportDate = quarter,
                        FilingDate = quarter.AddDays(45),
                        Aum = 100_000,
                        PositionCount = 1,
                        StockCount = 1,
                    }
                );
                if (!listingMissing)
                    seed.Add(
                        new StockQuarterlyListingActivity
                        {
                            EquityIssuerId = stock.Id,
                            ReportDate = quarter,
                            PriceSeriesTicker = "AAPL",
                        }
                    );
            }
            await seed.SaveChangesAsync();
        }

        var scopeFactory = ScopeFactory();
        var refreshService = new HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        );
        var worker = new InstantTickWorker(scopeFactory, refreshService);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        await WaitForSnapshots(async ctx =>
            await ctx.Set<StockQuarterlyListingActivity>()
                .CountAsync(row => row.CurrentFilerCount == 1) >= quarters.Count
            && await ctx.Set<StockQuarterlyRankingActivity>()
                .CountAsync(row => row.CurrentFilerCount == 1) >= quarters.Count
        );
        await worker.StopAsync(CancellationToken.None);

        await using var read = FreshContext();
        (
            await read.Set<StockQuarterlyListingActivity>()
                .Where(row => row.CurrentFilerCount == 1)
                .Select(row => row.ReportDate)
                .OrderBy(date => date)
                .ToListAsync()
        )
            .Should()
            .Equal(quarters);
        (
            await read.Set<StockQuarterlyRankingActivity>()
                .Where(row => row.CurrentFilerCount == 1)
                .Select(row => row.ReportDate)
                .OrderBy(date => date)
                .ToListAsync()
        )
            .Should()
            .Equal(quarters);
    }

    [Fact]
    public async Task ExecuteAsync_Schedule13DGEventDates_DoNotRetriggerFullBackfill()
    {
        // Schedule 13D/G rows carry per-day EVENT dates as ReportDate, so the
        // all-types distinct-quarter count always exceeds what the rebuild can
        // ever materialise (it enumerates 13F quarters only). The coverage
        // gate must ignore them — otherwise every boot re-runs the full
        // backfill forever. Five fully-covered 13F quarters are seeded so the
        // oldest lies beyond the 4-quarter daily safety-net: a sentinel there
        // survives iff the full backfill did NOT run.
        var quarters = Enumerable
            .Range(0, 5)
            .Select(i => new DateOnly(2023, 12, 31).AddMonths(3 * i))
            .ToList();
        var oldest = quarters[0];
        var recent = quarters.Skip(1).ToList();
        InstitutionalHolder holder;
        EquityIssuer aapl;
        await using (var seed = FreshContext())
        {
            var tech = new Sector { Name = "Technology" };
            seed.Add(tech);
            await seed.SaveChangesAsync();
            var industry = new Industry { Name = "Software", SectorId = tech.Id };
            seed.Add(industry);
            await seed.SaveChangesAsync();
            aapl = Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "AAPL",
                Name: "Apple",
                Cik: "C0000320193",
                IndustryId: industry.Id
            );
            seed.Add(aapl);
            holder = new InstitutionalHolder { Cik = "H001", Name = "Holder H001" };
            seed.Add(holder);
            await seed.SaveChangesAsync();
            foreach (var quarter in quarters)
            {
                seed.Add(MakeHolding(aapl, holder, quarter, 100_000, $"acc-{quarter}"));
                seed.Add(
                    new AumQuarterlySnapshot
                    {
                        ReportDate = quarter,
                        TotalValue = 999_999_999, // sentinel — only the safety-net window may overwrite it
                        FilerCount = 1,
                        PositionCount = 1,
                        StockCount = 1,
                        FilingCount = 1,
                        RankedAt = DateTime.UtcNow,
                        // Older than the freshness window, so the safety net rebuilds the recent quarters.
                        ComputedAt = DateTime.UtcNow.AddHours(-25),
                    }
                );
                seed.Add(
                    new StockQuarterlyActivity
                    {
                        EquityIssuerId = aapl.Id,
                        ReportDate = quarter,
                        CurrentShares = 1_000,
                        CurrentValue = 100_000,
                        CurrentFilerCount = 1,
                    }
                );
                seed.Add(
                    new HolderQuarterlySnapshot
                    {
                        InstitutionalHolderId = holder.Id,
                        ReportDate = quarter,
                        FilingDate = quarter.AddDays(45),
                        Aum = 100_000,
                        PositionCount = 1,
                        StockCount = 1,
                    }
                );
                seed.Add(
                    new StockQuarterlyListingActivity
                    {
                        EquityIssuerId = aapl.Id,
                        ReportDate = quarter,
                        PriceSeriesTicker = aapl.Presentation.Listing.Ticker,
                        CurrentShares = 1_000,
                        CurrentValue = 100_000,
                        CurrentFilerCount = 1,
                        HolderValueSquaredSum = 100_000d * 100_000,
                        TopOneValue = 100_000,
                        TopFiveValue = 100_000,
                        TopTenValue = 100_000,
                    }
                );
            }
            // 13D/G event dates that are not 13F quarter ends — these must not
            // count towards the coverage the gate expects the rebuild to reach.
            seed.Add(
                MakeHolding(
                    aapl,
                    holder,
                    new DateOnly(2024, 2, 14),
                    50_000,
                    "acc-13d",
                    FilingType.Schedule13D
                )
            );
            seed.Add(
                MakeHolding(
                    aapl,
                    holder,
                    new DateOnly(2024, 11, 15),
                    60_000,
                    "acc-13g",
                    FilingType.Schedule13G
                )
            );
            await seed.SaveChangesAsync();
        }

        var scopeFactory = ScopeFactory();
        var refreshService = new HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        );
        var worker = new InstantTickWorker(scopeFactory, refreshService);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        // Wait until the daily safety-net has rebuilt the 4 recent quarters
        // (their sentinels replaced by the true 100k total) so "the backfill
        // didn't run" is asserted after the worker has demonstrably cycled.
        await WaitForSnapshots(async ctx =>
            await ctx.Set<AumQuarterlySnapshot>()
                .CountAsync(s => recent.Contains(s.ReportDate) && s.TotalValue == 100_000)
            >= recent.Count
        );
        await worker.StopAsync(CancellationToken.None);

        await using var read = FreshContext();
        var oldestSnapshot = await read.Set<AumQuarterlySnapshot>()
            .SingleAsync(s => s.ReportDate == oldest);
        oldestSnapshot
            .TotalValue.Should()
            .Be(
                999_999_999,
                "the oldest quarter is outside the safety-net window, so only the full backfill could rewrite it — and full coverage of the 13F quarters means it must not have run"
            );
    }

    [Fact]
    public async Task ExecuteAsync_NoHoldings_DoesNotCreatePhantomSnapshotRows()
    {
        // No holdings seeded — the worker should not invent rows out of nothing.
        var scopeFactory = ScopeFactory();
        var refreshService = new HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        );
        var worker = new InstantTickWorker(scopeFactory, refreshService);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StartAsync(cts.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(300), cts.Token);
        await worker.StopAsync(CancellationToken.None);

        await using var read = FreshContext();
        (await read.Set<AumQuarterlySnapshot>().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_RecentSnapshotsFresh_SkipsTheSafetyNetCycle()
    {
        // A boot inside the freshness window must not rebuild the recent quarters: the
        // sentinel rows survive a second of the 1ms loop, which would otherwise have
        // overwritten them hundreds of times.
        await SeedTwoQuarters();
        var computedAt = DateTime.UtcNow.AddHours(-1);
        await SeedFullCoverage(computedAt);

        var scopeFactory = ScopeFactory();
        var refreshService = new HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        );
        var worker = new InstantTickWorker(scopeFactory, refreshService);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        await Task.Delay(TimeSpan.FromSeconds(1));
        await worker.StopAsync(CancellationToken.None);

        await using var read = FreshContext();
        var snapshots = await read.Set<AumQuarterlySnapshot>().ToListAsync();
        snapshots.Should().HaveCount(2);
        snapshots
            .Should()
            .OnlyContain(s => s.TotalValue == 999_999_999, "fresh quarters are left alone");
        snapshots
            .Select(s => s.ComputedAt)
            .Should()
            .AllSatisfy(c => c.Should().BeCloseTo(computedAt, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ExecuteAsync_RecentSnapshotsFreshButDirty_LeavesThemToTheDrain()
    {
        // Dirty quarters belong to the drain; a boot inside the window leaves them and their
        // flag alone.
        await SeedTwoQuarters();
        var computedAt = DateTime.UtcNow.AddHours(-1);
        await SeedFullCoverage(computedAt);
        var dirtyAt = DateTime.UtcNow.AddMinutes(-5);
        await using (var mark = FreshContext())
        {
            await mark.Set<AumQuarterlySnapshot>()
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.DirtyAt, dirtyAt));
        }

        var scopeFactory = ScopeFactory();
        var refreshService = new HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        );
        var worker = new InstantTickWorker(scopeFactory, refreshService);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        await Task.Delay(TimeSpan.FromSeconds(1));
        await worker.StopAsync(CancellationToken.None);

        await using var read = FreshContext();
        var snapshots = await read.Set<AumQuarterlySnapshot>().ToListAsync();
        snapshots.Should().HaveCount(2);
        snapshots
            .Should()
            .OnlyContain(s => s.TotalValue == 999_999_999, "dirty quarters belong to the drain");
        snapshots
            .Select(s => s.DirtyAt)
            .Should()
            .AllSatisfy(d => d.Should().BeCloseTo(dirtyAt, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ExecuteAsync_RecentSnapshotsStale_RebuildsThem()
    {
        await SeedTwoQuarters();
        await SeedFullCoverage(DateTime.UtcNow.AddHours(-25));

        var scopeFactory = ScopeFactory();
        var refreshService = new HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        );
        var worker = new InstantTickWorker(scopeFactory, refreshService);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        await WaitForSnapshots(async ctx =>
            await ctx.Set<AumQuarterlySnapshot>()
                .AnyAsync(s => s.ReportDate == Q4 && s.TotalValue == 200_000)
        );
        await worker.StopAsync(CancellationToken.None);

        await using var read = FreshContext();
        var q4 = await read.Set<AumQuarterlySnapshot>().SingleAsync(s => s.ReportDate == Q4);
        q4.TotalValue.Should().Be(200_000, "a quarter outside the freshness window is rebuilt");
    }

    // Every position is under a symbol two funds of one trust have used and nothing says which, so
    // the quarters rank nothing. That is their rebuilt state, not a missing one.
    [Fact]
    public async Task ExecuteAsync_QuartersThatRankNothing_CountAsCovered()
    {
        await SeedTwoQuarters();
        await using (var seed = FreshContext())
        {
            var trust = await seed.Set<EquityIssuer>()
                .Include(issuer => issuer.Securities)
                    .ThenInclude(security => security.Listings)
                .SingleAsync();
            trust.Securities.Single().Listings.Single().IsReferenceListed = true;
            seed.Add(
                new EquityListing
                {
                    Security = new EquitySecurity { EquityIssuerId = trust.Id },
                    Ticker = "AAPL",
                    MarketCountryCode = "US",
                    WasReferenceListed = true,
                    Active = false,
                }
            );
            await seed.SaveChangesAsync();
        }
        var scopeFactory = ScopeFactory();
        var refreshService = new HoldingsAggregateRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance
        );
        await refreshService.RebuildAllAsync(CancellationToken.None);
        const long sentinel = 999_999_999;
        await using (var mark = FreshContext())
        {
            (await mark.Set<StockQuarterlyRankingActivity>().AnyAsync()).Should().BeFalse();
            (await mark.Set<StockQuarterlyActivity>().CountAsync()).Should().BeGreaterThan(0);
            await mark.Set<AumQuarterlySnapshot>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.TotalValue, sentinel));
        }

        var worker = new InstantTickWorker(scopeFactory, refreshService);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        await using var read = FreshContext();
        (await read.Set<AumQuarterlySnapshot>().Select(row => row.TotalValue).ToListAsync())
            .Should()
            .OnlyContain(value => value == sentinel, "nothing was rebuilt a second time");
    }

    // Every snapshot family for both seeded quarters, so the boot backfill sees full
    // coverage and only the daily cycle's freshness decision remains.
    private async Task SeedFullCoverage(DateTime computedAt)
    {
        await using var seed = FreshContext();
        var aapl = await seed.Set<EquityIssuer>().SingleAsync();
        var holder = await seed.Set<InstitutionalHolder>().SingleAsync();
        foreach (var quarter in new[] { Q3, Q4 })
        {
            seed.Add(
                new AumQuarterlySnapshot
                {
                    ReportDate = quarter,
                    TotalValue = 999_999_999,
                    FilerCount = 99,
                    PositionCount = 99,
                    StockCount = 99,
                    FilingCount = 99,
                    RankedAt = DateTime.UtcNow,
                    ComputedAt = computedAt,
                }
            );
            seed.Add(
                new StockQuarterlyActivity
                {
                    EquityIssuerId = aapl.Id,
                    ReportDate = quarter,
                    CurrentShares = 1_000,
                    CurrentValue = 100_000,
                    CurrentFilerCount = 1,
                    ComputedAt = computedAt,
                }
            );
            seed.Add(
                new StockQuarterlyListingActivity
                {
                    EquityIssuerId = aapl.Id,
                    ReportDate = quarter,
                    PriceSeriesTicker = aapl.Presentation.Listing.Ticker,
                    CurrentShares = 1_000,
                    CurrentValue = 100_000,
                    CurrentFilerCount = 1,
                    HolderValueSquaredSum = 100_000d * 100_000,
                    TopOneValue = 100_000,
                    TopFiveValue = 100_000,
                    TopTenValue = 100_000,
                    ComputedAt = computedAt,
                }
            );
            seed.Add(
                new HolderQuarterlySnapshot
                {
                    InstitutionalHolderId = holder.Id,
                    ReportDate = quarter,
                    FilingDate = quarter.AddDays(45),
                    Aum = 100_000,
                    PositionCount = 1,
                    StockCount = 1,
                    ComputedAt = computedAt,
                }
            );
        }
        await seed.SaveChangesAsync();
    }

    private async Task SeedTwoQuarters()
    {
        await using var seed = FreshContext();
        var tech = new Sector { Name = "Technology" };
        seed.Add(tech);
        await seed.SaveChangesAsync();
        var industry = new Industry { Name = "Software", SectorId = tech.Id };
        seed.Add(industry);
        await seed.SaveChangesAsync();
        EquityIssuer aapl = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple",
            Cik: "C0000320193",
            IndustryId: industry.Id
        );
        seed.Add(aapl);
        var holder = new InstitutionalHolder { Cik = "H001", Name = "Holder H001" };
        seed.Add(holder);
        await seed.SaveChangesAsync();
        seed.AddRange(
            MakeHolding(aapl, holder, Q3, 100_000, "acc-q3"),
            MakeHolding(aapl, holder, Q4, 200_000, "acc-q4")
        );
        await seed.SaveChangesAsync();
    }

    private static InstitutionalHolding MakeHolding(
        EquityIssuer stock,
        InstitutionalHolder holder,
        DateOnly reportDate,
        long value,
        string accession,
        FilingType filingType = FilingType.Form13F
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            InstitutionalHolderId = holder.Id,
            FilingType = filingType,
            FilingDate = reportDate.AddDays(45),
            ReportDate = reportDate,
            Shares = value / 100,
            Value = value,
            ShareType = ShareType.Shares,
            InvestmentDiscretion = InvestmentDiscretion.Sole,
            AccessionNumber = accession,
            Cusip =
                $"{stock.Presentation.Listing.Ticker[..Math.Min(4, stock.Presentation.Listing.Ticker.Length)]}{stock.Id.GetHashCode():X8}"[
                    ..9
                ],
        };
}
