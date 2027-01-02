using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Data.Models.Taxonomies;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.IntegrationTests.Helpers;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Contract for <see cref="AumSnapshotDrainWorker"/>: each tick rebuilds the
/// snapshots whose <see cref="AumQuarterlySnapshot.DirtyAt"/> is older than
/// the cooldown and clears the flag. Events landing inside the cooldown
/// window coalesce into a single rebuild.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class AumSnapshotDrainWorkerTests : IAsyncLifetime
{
    private readonly ParadeDbFixture _fixture;
    private readonly List<Equibles.Data.EquiblesFinancialDbContext> _contexts = [];

    public AumSnapshotDrainWorkerTests(ParadeDbFixture fixture) => _fixture = fixture;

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

    private static readonly DateOnly Q4 = new(2024, 12, 31);

    private IServiceScopeFactory BuildScopeFactory()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(_ => CreateScopeFromFixture());
        return scopeFactory;
    }

    private IServiceScope CreateScopeFromFixture()
    {
        var ctx = FreshContext();
        var scope = Substitute.For<IServiceScope>();
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(typeof(Equibles.Data.EquiblesFinancialDbContext)).Returns(ctx);
        scope.ServiceProvider.Returns(provider);
        return scope;
    }

    private HoldingsAggregateRefreshService BuildRefreshService() =>
        new(BuildScopeFactory(), NullLogger<HoldingsAggregateRefreshService>.Instance);

    private TestableDrainWorker BuildWorker(
        TimeSpan? cooldown = null,
        WorkerCycleGate cycleGate = null
    ) =>
        new(
            BuildScopeFactory(),
            BuildRefreshService(),
            NullLogger<AumSnapshotDrainWorker>.Instance,
            cooldown ?? TimeSpan.Zero,
            cycleGate: cycleGate
        );

    [Fact]
    public async Task DrainOnce_NoDirtyRows_CompletesWhileGateIsFull()
    {
        await SeedHoldings();
        await using (var seed = FreshContext())
        {
            seed.Add(
                new AumQuarterlySnapshot
                {
                    ReportDate = Q4,
                    TotalValue = 999L,
                    DirtyAt = null,
                }
            );
            await seed.SaveChangesAsync();
        }

        using var gate = new WorkerCycleGate(
            Options.Create(new WorkerCycleGateOptions { MaxConcurrentCycles = 1 })
        );
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var held = await gate.Acquire(timeout.Token);
        await BuildWorker(cycleGate: gate).DrainOnce(timeout.Token);

        await using var read = FreshContext();
        var aum = await read.Set<AumQuarterlySnapshot>().SingleAsync(s => s.ReportDate == Q4);
        aum.TotalValue.Should().Be(999L, "no rebuild ran — stale stub value is intact");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrainOnce_RebuildFailsOrIsCancelled_RearmsDirtyRowAndReleasesPermit(
        bool cancel
    )
    {
        await SeedHoldings();
        await using (var seed = FreshContext())
        {
            seed.Add(
                new AumQuarterlySnapshot { ReportDate = Q4, DirtyAt = DateTime.UtcNow.AddHours(-2) }
            );
            await seed.SaveChangesAsync();
        }

        using var gate = new WorkerCycleGate(
            Options.Create(new WorkerCycleGateOptions { MaxConcurrentCycles = 1 })
        );
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var scopeFactory = BuildScopeFactory();
        bool? rebuildCouldAcquire = null;
        var refresh = new CallbackBeforeCombinedRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance,
            ct =>
            {
                rebuildCouldAcquire = gate.TryAcquire(out var unexpected);
                unexpected.Dispose();
                if (!cancel)
                    throw new InvalidOperationException("Rebuild failed");
                timeout.Cancel();
                return Task.FromCanceled(ct);
            }
        );
        using var worker = new TestableDrainWorker(
            scopeFactory,
            refresh,
            NullLogger<AumSnapshotDrainWorker>.Instance,
            TimeSpan.Zero,
            cycleGate: gate
        );

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                worker.DrainOnce(timeout.Token)
            );
        else
            await worker.DrainOnce(timeout.Token);

        rebuildCouldAcquire.Should().BeFalse("the actual rebuild held the only permit");
        gate.TryAcquire(out var released).Should().BeTrue();
        using var permit = released;
        await using var verify = FreshContext();
        var snapshot = await verify.Set<AumQuarterlySnapshot>().SingleAsync();
        snapshot.DirtyAt.Should().NotBeNull().And.BeBefore(DateTime.UtcNow);
    }

    [Fact]
    public async Task DrainOnce_DirtyAndPastCooldown_RebuildsAndClearsDirtyAt()
    {
        await SeedHoldings();
        await using (var seed = FreshContext())
        {
            // Stale stub TotalValue forces the assertion to verify a real rebuild ran.
            seed.Add(
                new AumQuarterlySnapshot
                {
                    ReportDate = Q4,
                    TotalValue = 999L,
                    FilerCount = 0,
                    PositionCount = 0,
                    StockCount = 0,
                    FilingCount = 0,
                    DirtyAt = DateTime.UtcNow.AddHours(-2),
                }
            );
            await seed.SaveChangesAsync();
        }

        await BuildWorker().DrainOnce(CancellationToken.None);

        await using var read = FreshContext();
        var aum = await read.Set<AumQuarterlySnapshot>().SingleAsync(s => s.ReportDate == Q4);
        aum.TotalValue.Should().Be(300_000L, "rebuild replaced the stale stub value");
        aum.DirtyAt.Should().BeNull("drain cleared the flag after rebuild");
    }

    [Fact]
    public async Task DrainOnce_DirtyButInsideCooldown_LeavesAlone()
    {
        await SeedHoldings();
        var dirtyAt = DateTime.UtcNow.AddMinutes(-10);
        await using (var seed = FreshContext())
        {
            seed.Add(
                new AumQuarterlySnapshot
                {
                    ReportDate = Q4,
                    TotalValue = 999L,
                    DirtyAt = dirtyAt,
                }
            );
            await seed.SaveChangesAsync();
        }

        // Real-world cooldown of 1h — the dirty timestamp is only 10 min old.
        await BuildWorker(cooldown: TimeSpan.FromHours(1)).DrainOnce(CancellationToken.None);

        await using var read = FreshContext();
        var aum = await read.Set<AumQuarterlySnapshot>().SingleAsync(s => s.ReportDate == Q4);
        aum.TotalValue.Should().Be(999L, "still inside the cooldown — no rebuild");
        aum.DirtyAt.Should()
            .NotBeNull()
            .And.Subject.As<DateTime?>()
            .Value.Should()
            .BeCloseTo(dirtyAt, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DrainOnce_DirtyAtChangedDuringRebuild_LeavesFlagSetForNextTick()
    {
        await SeedHoldings();
        var staleDirtyAt = DateTime.UtcNow.AddHours(-2);
        var newDirtyAt = DateTime.UtcNow;
        await using (var seed = FreshContext())
        {
            seed.Add(
                new AumQuarterlySnapshot
                {
                    ReportDate = Q4,
                    TotalValue = 999L,
                    DirtyAt = staleDirtyAt,
                }
            );
            await seed.SaveChangesAsync();
        }

        // Override RebuildQuarterAsync via a derived refresh service: while the
        // "rebuild" is in flight, simulate a new consumer event landing by
        // updating DirtyAt to a different timestamp. The drain's optimistic
        // clear should see DirtyAt no longer matches and leave the row dirty.
        var racingRefresh = new RacingRefreshService(
            BuildScopeFactory(),
            NullLogger<HoldingsAggregateRefreshService>.Instance,
            onRebuild: async ct =>
            {
                await using var mutate = FreshContext();
                var activeClaim = await mutate
                    .Set<AumQuarterlySnapshot>()
                    .Where(s => s.ReportDate == Q4)
                    .Select(s => s.DirtyAt)
                    .SingleAsync(ct);
                activeClaim
                    .Should()
                    .NotBeNull("request paths must see the snapshot as dirty during rebuild")
                    .And.Subject.As<DateTime?>()
                    .Value.Should()
                    .BeAfter(DateTime.UtcNow, "the drain owns a recoverable future-dated lease");
                await mutate
                    .Set<AumQuarterlySnapshot>()
                    .Where(s => s.ReportDate == Q4)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.DirtyAt, newDirtyAt), ct);
            }
        );
        var worker = new TestableDrainWorker(
            BuildScopeFactory(),
            racingRefresh,
            NullLogger<AumSnapshotDrainWorker>.Instance,
            cooldown: TimeSpan.Zero
        );

        await worker.DrainOnce(CancellationToken.None);

        await using var read = FreshContext();
        var aum = await read.Set<AumQuarterlySnapshot>().SingleAsync(s => s.ReportDate == Q4);
        aum.DirtyAt.Should()
            .NotBeNull()
            .And.Subject.As<DateTime?>()
            .Value.Should()
            .BeCloseTo(
                newDirtyAt,
                TimeSpan.FromSeconds(1),
                "drain saw DirtyAt changed and skipped clear"
            );
    }

    [Fact]
    public async Task DrainOnce_RebuildRenewsClaimBeforeClearingDirtyAt()
    {
        await SeedHoldings();
        var dirtyAt = DateTime.UtcNow.AddHours(-2);
        await using (var seed = FreshContext())
        {
            seed.Add(new AumQuarterlySnapshot { ReportDate = Q4, DirtyAt = dirtyAt });
            await seed.SaveChangesAsync();
        }

        var renewalObserved = false;
        var scopeFactory = BuildScopeFactory();
        var worker = new TestableDrainWorker(
            scopeFactory,
            new RacingRefreshService(
                scopeFactory,
                NullLogger<HoldingsAggregateRefreshService>.Instance,
                async ct =>
                {
                    await WaitForClaimRenewal(ct);
                    renewalObserved = true;
                }
            ),
            NullLogger<AumSnapshotDrainWorker>.Instance,
            cooldown: TimeSpan.Zero,
            claimLease: TimeSpan.FromMinutes(1),
            claimRenewInterval: TimeSpan.FromMilliseconds(50)
        );

        await worker.DrainOnce(CancellationToken.None);
        renewalObserved.Should().BeTrue("the rebuild waited for a persisted lease renewal");

        await using var read = FreshContext();
        var snapshot = await read.Set<AumQuarterlySnapshot>().SingleAsync();
        snapshot.DirtyAt.Should().BeNull("the renewed lease remained active through completion");
    }

    [Fact]
    public async Task DrainOnce_TransactionalRebuildDoesNotBlockClaimRenewal()
    {
        await SeedHoldings();
        var dirtyAt = DateTime.UtcNow.AddHours(-2);
        await using (var seed = FreshContext())
        {
            seed.Add(new AumQuarterlySnapshot { ReportDate = Q4, DirtyAt = dirtyAt });
            await seed.SaveChangesAsync();
        }

        var renewalObserved = false;
        var scopeFactory = BuildScopeFactory();
        var worker = new TestableDrainWorker(
            scopeFactory,
            new CallbackBeforeCombinedRefreshService(
                scopeFactory,
                NullLogger<HoldingsAggregateRefreshService>.Instance,
                async ct =>
                {
                    await WaitForClaimRenewal(ct);
                    renewalObserved = true;
                }
            ),
            NullLogger<AumSnapshotDrainWorker>.Instance,
            cooldown: TimeSpan.Zero,
            claimLease: TimeSpan.FromMinutes(1),
            claimRenewInterval: TimeSpan.FromMilliseconds(50)
        );

        await worker.DrainOnce(CancellationToken.None);
        renewalObserved.Should().BeTrue("the rebuild waited for a persisted lease renewal");

        await using var read = FreshContext();
        var snapshot = await read.Set<AumQuarterlySnapshot>().SingleAsync();
        snapshot
            .DirtyAt.Should()
            .BeNull("the transaction leaves the lease row unlocked until publication");
    }

    [Fact]
    public async Task DrainOnce_MissingRankingGenerationRunsBeforeMaterializedQuarter()
    {
        await SeedHoldings();
        var missingDate = new DateOnly(2025, 3, 31);
        var dirtyAt = DateTime.UtcNow.AddHours(-2);
        await using (var seed = FreshContext())
        {
            // Ranked, whatever it ranks: a quarter without a ranking row is not one still to do.
            seed.AddRange(
                new AumQuarterlySnapshot
                {
                    ReportDate = Q4,
                    DirtyAt = dirtyAt,
                    RankedAt = dirtyAt,
                },
                new AumQuarterlySnapshot { ReportDate = missingDate, DirtyAt = dirtyAt }
            );
            await seed.SaveChangesAsync();
        }

        var rebuildOrder = new List<DateOnly>();
        var scopeFactory = BuildScopeFactory();
        var worker = new TestableDrainWorker(
            scopeFactory,
            new RecordingRefreshService(
                scopeFactory,
                NullLogger<HoldingsAggregateRefreshService>.Instance,
                rebuildOrder
            ),
            NullLogger<AumSnapshotDrainWorker>.Instance,
            cooldown: TimeSpan.Zero
        );

        await worker.DrainOnce(CancellationToken.None);

        rebuildOrder.Should().Equal(missingDate, Q4);
    }

    [Fact]
    public async Task DrainOnce_ExpiredUnrenewedClaimIsRearmedInsteadOfCleared()
    {
        var dirtyAt = DateTime.UtcNow.AddHours(-2);
        await using (var seed = FreshContext())
        {
            seed.Add(new AumQuarterlySnapshot { ReportDate = Q4, DirtyAt = dirtyAt });
            await seed.SaveChangesAsync();
        }

        var scopeFactory = BuildScopeFactory();
        var worker = new TestableDrainWorker(
            scopeFactory,
            new DelayedRefreshService(
                scopeFactory,
                NullLogger<HoldingsAggregateRefreshService>.Instance,
                TimeSpan.FromMilliseconds(80)
            ),
            NullLogger<AumSnapshotDrainWorker>.Instance,
            cooldown: TimeSpan.Zero,
            claimLease: TimeSpan.FromMilliseconds(20),
            claimRenewInterval: TimeSpan.FromSeconds(5)
        );

        await worker.DrainOnce(CancellationToken.None);

        await using var read = FreshContext();
        var snapshot = await read.Set<AumQuarterlySnapshot>().SingleAsync();
        snapshot
            .DirtyAt.Should()
            .NotBeNull("an expired claim is never cleared")
            .And.Subject.As<DateTime?>()
            .Value.Should()
            .BeCloseTo(dirtyAt, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DrainOnce_LateRenewalCannotResurrectExpiredClaimAfterEvent()
    {
        await SeedHoldings();
        var dirtyAt = DateTime.UtcNow.AddHours(-2);
        await using (var seed = FreshContext())
        {
            seed.Add(new AumQuarterlySnapshot { ReportDate = Q4, DirtyAt = dirtyAt });
            await seed.SaveChangesAsync();
        }

        var scopeFactory = BuildScopeFactory();
        var racingRefresh = new RacingRefreshService(
            scopeFactory,
            NullLogger<HoldingsAggregateRefreshService>.Instance,
            onRebuild: async ct =>
            {
                // Let the lease expire, then simulate the consumer's keep-the-first-event
                // expression. An expired marker sorts before the new event and therefore stays
                // in place; the drain must not resurrect it when the delayed renewal runs.
                await Task.Delay(TimeSpan.FromMilliseconds(130), ct);
                var incoming = DateTime.UtcNow;
                await using var mutate = FreshContext();
                await mutate
                    .Set<AumQuarterlySnapshot>()
                    .Where(s => s.ReportDate == Q4)
                    .ExecuteUpdateAsync(
                        s =>
                            s.SetProperty(
                                x => x.DirtyAt,
                                x =>
                                    x.DirtyAt == null || x.DirtyAt > incoming ? incoming : x.DirtyAt
                            ),
                        ct
                    );
                await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
            }
        );
        var worker = new TestableDrainWorker(
            scopeFactory,
            racingRefresh,
            NullLogger<AumSnapshotDrainWorker>.Instance,
            cooldown: TimeSpan.Zero,
            claimLease: TimeSpan.FromMilliseconds(100),
            claimRenewInterval: TimeSpan.FromMilliseconds(200)
        );

        await worker.DrainOnce(CancellationToken.None);

        await using var read = FreshContext();
        var snapshot = await read.Set<AumQuarterlySnapshot>().SingleAsync();
        snapshot
            .DirtyAt.Should()
            .NotBeNull("an expired claim can only be rearmed, never renewed and cleared")
            .And.Subject.As<DateTime?>()
            .Value.Should()
            .BeCloseTo(dirtyAt, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DrainOnce_MultipleEventsCoalesceToSingleRebuild()
    {
        await SeedHoldings();
        await using (var seed = FreshContext())
        {
            seed.Add(
                new AumQuarterlySnapshot
                {
                    ReportDate = Q4,
                    TotalValue = 999L,
                    DirtyAt = DateTime.UtcNow.AddHours(-2),
                }
            );
            await seed.SaveChangesAsync();
        }

        // First drain: rebuilds and clears DirtyAt.
        await BuildWorker().DrainOnce(CancellationToken.None);

        // A second event arrives — consumer marks dirty again with a fresh timestamp.
        await using (var mark = FreshContext())
        {
            await mark.Set<AumQuarterlySnapshot>()
                .Where(s => s.ReportDate == Q4 && s.DirtyAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.DirtyAt, DateTime.UtcNow));
        }

        // Second drain (cooldown = zero → rebuild fires again).
        await BuildWorker().DrainOnce(CancellationToken.None);

        await using var read = FreshContext();
        var aum = await read.Set<AumQuarterlySnapshot>().SingleAsync(s => s.ReportDate == Q4);
        aum.DirtyAt.Should().BeNull();
        aum.TotalValue.Should().Be(300_000L);
    }

    // 2025-02-20 is past Q4 2024's filing deadline: the newest closed quarter is Q4 2024, so
    // Q3 2024 is the oldest quarter still on the ordinary cooldown and Q2 2024 is historical.
    private static readonly DateOnly PinnedToday = new(2025, 2, 20);
    private static readonly DateOnly Historical = new(2024, 6, 30);

    [Theory]
    [InlineData(2025, 2, 20, 2024, 9, 30)]
    [InlineData(2025, 2, 10, 2024, 6, 30)]
    public void RecentQuarterFloor_IsTheQuarterBeforeTheNewestClosedOne(
        int year,
        int month,
        int day,
        int floorYear,
        int floorMonth,
        int floorDay
    )
    {
        AumSnapshotDrainWorker
            .RecentQuarterFloor(new DateOnly(year, month, day))
            .Should()
            .Be(new DateOnly(floorYear, floorMonth, floorDay));
    }

    [Fact]
    public async Task DrainOnce_HistoricalQuarterInsideHistoricalCooldown_RestsWhileRecentQuarterDrains()
    {
        var dirtyAt = DateTime.UtcNow.AddHours(-2);
        await using (var seed = FreshContext())
        {
            seed.AddRange(
                new AumQuarterlySnapshot { ReportDate = Q4, DirtyAt = dirtyAt },
                new AumQuarterlySnapshot { ReportDate = Historical, DirtyAt = dirtyAt }
            );
            await seed.SaveChangesAsync();
        }

        var rebuilt = new List<DateOnly>();
        var scopeFactory = BuildScopeFactory();
        var worker = new TestableDrainWorker(
            scopeFactory,
            new RecordingRefreshService(
                scopeFactory,
                NullLogger<HoldingsAggregateRefreshService>.Instance,
                rebuilt
            ),
            NullLogger<AumSnapshotDrainWorker>.Instance,
            cooldown: TimeSpan.FromHours(1),
            historicalCooldown: TimeSpan.FromHours(24),
            today: PinnedToday
        );

        await worker.DrainOnce(CancellationToken.None);

        rebuilt.Should().Equal(Q4);
        await using var read = FreshContext();
        var resting = await read.Set<AumQuarterlySnapshot>()
            .SingleAsync(s => s.ReportDate == Historical);
        resting
            .DirtyAt.Should()
            .NotBeNull("a historical quarter waits the longer cooldown")
            .And.Subject.As<DateTime?>()
            .Value.Should()
            .BeCloseTo(dirtyAt, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DrainOnce_HistoricalQuarterPastHistoricalCooldown_Rebuilds()
    {
        await using (var seed = FreshContext())
        {
            seed.Add(
                new AumQuarterlySnapshot
                {
                    ReportDate = Historical,
                    DirtyAt = DateTime.UtcNow.AddHours(-25),
                }
            );
            await seed.SaveChangesAsync();
        }

        var rebuilt = new List<DateOnly>();
        var scopeFactory = BuildScopeFactory();
        var worker = new TestableDrainWorker(
            scopeFactory,
            new RecordingRefreshService(
                scopeFactory,
                NullLogger<HoldingsAggregateRefreshService>.Instance,
                rebuilt
            ),
            NullLogger<AumSnapshotDrainWorker>.Instance,
            cooldown: TimeSpan.FromHours(1),
            historicalCooldown: TimeSpan.FromHours(24),
            today: PinnedToday
        );

        await worker.DrainOnce(CancellationToken.None);

        rebuilt.Should().Equal(Historical);
        await using var read = FreshContext();
        var snapshot = await read.Set<AumQuarterlySnapshot>()
            .SingleAsync(s => s.ReportDate == Historical);
        snapshot.DirtyAt.Should().BeNull("the historical cooldown had elapsed");
    }

    /// <summary>
    /// Drain worker that lets tests override the cooldown so a "two-hour-old"
    /// dirty flag can be drained in a sub-second test.
    /// </summary>
    private sealed class TestableDrainWorker : AumSnapshotDrainWorker
    {
        private readonly TimeSpan _cooldown;
        private readonly TimeSpan? _claimLease;
        private readonly TimeSpan? _claimRenewInterval;
        private readonly TimeSpan? _historicalCooldown;
        private readonly DateOnly? _today;

        public TestableDrainWorker(
            IServiceScopeFactory scopeFactory,
            HoldingsAggregateRefreshService refreshService,
            ILogger<AumSnapshotDrainWorker> logger,
            TimeSpan cooldown,
            TimeSpan? claimLease = null,
            TimeSpan? claimRenewInterval = null,
            TimeSpan? historicalCooldown = null,
            DateOnly? today = null,
            WorkerCycleGate cycleGate = null
        )
            : base(scopeFactory, refreshService, logger, cycleGate)
        {
            _cooldown = cooldown;
            _claimLease = claimLease;
            _claimRenewInterval = claimRenewInterval;
            _historicalCooldown = historicalCooldown;
            _today = today;
        }

        protected override TimeSpan StartupDelay => TimeSpan.Zero;
        protected override TimeSpan TickInterval => TimeSpan.FromMilliseconds(1);
        protected override TimeSpan Cooldown => _cooldown;

        // Tests seed Q4 2024, a historical quarter by the real calendar; unless a test pins the
        // clock, the historical tier collapses onto the ordinary cooldown so they drain at once.
        protected override TimeSpan HistoricalCooldown => _historicalCooldown ?? _cooldown;
        protected override DateOnly Today => _today ?? base.Today;
        protected override TimeSpan ClaimLease => _claimLease ?? base.ClaimLease;
        protected override TimeSpan ClaimRenewInterval =>
            _claimRenewInterval ?? base.ClaimRenewInterval;
    }

    private sealed class DelayedRefreshService : HoldingsAggregateRefreshService
    {
        private readonly TimeSpan _delay;

        public DelayedRefreshService(
            IServiceScopeFactory scopeFactory,
            ILogger<HoldingsAggregateRefreshService> logger,
            TimeSpan delay
        )
            : base(scopeFactory, logger)
        {
            _delay = delay;
        }

        public override Task RebuildQuarterAsync(
            DateOnly reportDate,
            CancellationToken cancellationToken
        ) => Task.Delay(_delay, cancellationToken);
    }

    private async Task WaitForClaimRenewal(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await using var read = FreshContext();
        var claims = read.Set<AumQuarterlySnapshot>()
            .Where(row => row.ReportDate == Q4)
            .Select(row => row.DirtyAt);
        var initial = await claims.SingleAsync(timeout.Token);
        initial.Should().NotBeNull("the drain owns a lease while rebuilding");
        // Observe the database write itself; a short wall-clock delay is not proof of renewal.
        while (
            await claims.SingleAsync(timeout.Token) is not { } renewed || renewed <= initial.Value
        )
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
    }

    private sealed class CallbackBeforeCombinedRefreshService : HoldingsAggregateRefreshService
    {
        private readonly Func<CancellationToken, Task> _beforeCombined;

        public CallbackBeforeCombinedRefreshService(
            IServiceScopeFactory scopeFactory,
            ILogger<HoldingsAggregateRefreshService> logger,
            Func<CancellationToken, Task> beforeCombined
        )
            : base(scopeFactory, logger)
        {
            _beforeCombined = beforeCombined;
        }

        protected override Task BeforeCombinedLaneRefresh(
            DateOnly reportDate,
            CancellationToken cancellationToken
        ) => _beforeCombined(cancellationToken);
    }

    private sealed class RecordingRefreshService : HoldingsAggregateRefreshService
    {
        private readonly List<DateOnly> _rebuildOrder;

        public RecordingRefreshService(
            IServiceScopeFactory scopeFactory,
            ILogger<HoldingsAggregateRefreshService> logger,
            List<DateOnly> rebuildOrder
        )
            : base(scopeFactory, logger)
        {
            _rebuildOrder = rebuildOrder;
        }

        public override Task RebuildQuarterAsync(
            DateOnly reportDate,
            CancellationToken cancellationToken
        )
        {
            _rebuildOrder.Add(reportDate);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Refresh-service double that, between rebuilding the snapshot and
    /// returning, invokes the supplied callback so a test can simulate a
    /// concurrent consumer event arriving mid-rebuild.
    /// </summary>
    private sealed class RacingRefreshService : HoldingsAggregateRefreshService
    {
        private readonly Func<CancellationToken, Task> _onRebuild;

        public RacingRefreshService(
            IServiceScopeFactory scopeFactory,
            ILogger<HoldingsAggregateRefreshService> logger,
            Func<CancellationToken, Task> onRebuild
        )
            : base(scopeFactory, logger)
        {
            _onRebuild = onRebuild;
        }

        public override async Task RebuildQuarterAsync(
            DateOnly reportDate,
            CancellationToken cancellationToken
        )
        {
            await base.RebuildQuarterAsync(reportDate, cancellationToken);
            await _onRebuild(cancellationToken);
        }
    }

    private async Task SeedHoldings()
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
        EquityIssuer msft = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MSFT",
            Name: "Microsoft",
            Cik: "C0000789019",
            IndustryId: industry.Id
        );
        seed.AddRange(aapl, msft);
        var holder = new InstitutionalHolder { Cik = "H001", Name = "Holder H001" };
        seed.Add(holder);
        await seed.SaveChangesAsync();
        seed.AddRange(
            MakeHolding(aapl, holder, Q4, 100_000, "acc-q4"),
            MakeHolding(msft, holder, Q4, 200_000, "acc-q4")
        );
        await seed.SaveChangesAsync();
    }

    private static InstitutionalHolding MakeHolding(
        EquityIssuer stock,
        InstitutionalHolder holder,
        DateOnly reportDate,
        long value,
        string accession
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            InstitutionalHolderId = holder.Id,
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
