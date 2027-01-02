using System.Diagnostics;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Holdings13FRealtimeWorker.DoWork was uncovered (25%) — only
/// ValidateConfiguration had a unit pin. Drives DoWork with an
/// `ISecEdgarClient` whose daily-index always returns no entries, so the
/// ingestion service short-circuits with zero filings and the worker logs
/// the cycle-complete line. Covers the worker's scope resolution, the call
/// into the ingestion service, and the final log emit.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class Holdings13FRealtimeWorkerDoWorkTests : IAsyncLifetime
{
    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];

    public Holdings13FRealtimeWorkerDoWorkTests(ParadeDbFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var ctx in _contexts)
            ctx.Dispose();
        return Task.CompletedTask;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        ) => Messages.Add(formatter(state, exception));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose() { }
        }
    }

    private sealed class TestableHoldings13FRealtimeWorker : Holdings13FRealtimeWorker
    {
        public TestableHoldings13FRealtimeWorker(
            ILogger<Holdings13FRealtimeWorker> logger,
            IServiceScopeFactory scopeFactory,
            ErrorReporter errorReporter,
            IOptions<WorkerOptions> workerOptions,
            IConfiguration configuration
        )
            : base(logger, scopeFactory, errorReporter, workerOptions, configuration) { }

        public Task InvokeDoWork(CancellationToken ct) => DoWork(ct);

        public TimeSpan? Recheck { get; set; }

        protected override TimeSpan RecoveryRecheckInterval =>
            Recheck ?? base.RecoveryRecheckInterval;

        public Task InvokeWait(CancellationToken ct) => WaitForNextCycle(SleepInterval, ct);

        public Task InvokeWait(TimeSpan interval) =>
            WaitForNextCycle(interval, CancellationToken.None);
    }

    [Fact]
    public async Task StartAsync_BusyHeavyGateAndStartupPacer_StillReachesEdgar()
    {
        using var gate = new WorkerCycleGate(
            Options.Create(
                new WorkerCycleGateOptions
                {
                    MaxConcurrentCycles = 1,
                    StartupPaceIntervalMilliseconds = 3_600_000,
                }
            )
        );
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var held = await gate.Acquire(timeout.Token);
        await gate.PaceStartup(timeout.Token);
        var reachedEdgar = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var edgar = EmptyEdgar();
        edgar
            .GetDailyIndex(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                reachedEdgar.TrySetResult();
                return new List<EdgarDailyIndexEntry>();
            });
        using var worker = Worker(
            edgar,
            new CapturingLogger<Holdings13FRealtimeWorker>(),
            null,
            out _,
            gate
        );

        try
        {
            await worker.StartAsync(timeout.Token);
            await reachedEdgar.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await worker.StopAsync(stop.Token);
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 11)]
    public async Task DoWork_EmptyDailyIndex_PreservesConcurrentReset(
        bool concurrentReset,
        int pendingFailures
    )
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using (var seed = _fixture.CreateDbContext())
        {
            if (concurrentReset || pendingFailures > 0)
            {
                seed.Set<RealtimeSweepState>()
                    .Add(
                        new RealtimeSweepState
                        {
                            WorkerName = Holdings13FRealtimeWorker.WorkerStateName,
                            SweptThrough = pendingFailures > 0 ? new DateOnly(2020, 1, 1) : today,
                        }
                    );
                await seed.SaveChangesAsync();
            }
        }
        await using (var seed = _fixture.CreateDbContext())
        {
            var failures = new HoldingsImportFailureRepository(seed);
            for (var i = 0; i < pendingFailures; i++)
                await failures.Record(
                    $"pending-{i}",
                    $"{1000 + i}",
                    today,
                    today,
                    HoldingsImportFailureReason.MissingSourcePosition,
                    CancellationToken.None
                );
        }
        var resetApplied = false;
        var edgarClient = Substitute.For<ISecEdgarClient>();
        edgarClient
            .GetCompanyFilings(Arg.Any<string>(), null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns([]);
        // EDGAR still publishes every omitted filing here, so the refusal, not the withdrawn
        // rule, is what defers each filer.
        edgarClient
            .FilingExists(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        edgarClient
            .GetDailyIndex(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (concurrentReset && !resetApplied)
                {
                    resetApplied = true;
                    await using var reset = _fixture.CreateDbContext();
                    await new RealtimeSweepStateRepository(reset).Rewind(
                        Holdings13FRealtimeWorker.WorkerStateName,
                        today.AddDays(-90),
                        CancellationToken.None
                    );
                }
                return new List<EdgarDailyIndexEntry>();
            });

        var logger = new CapturingLogger<Holdings13FRealtimeWorker>();
        var worker = Worker(edgarClient, logger);

        await worker.InvokeDoWork(CancellationToken.None);

        if (pendingFailures > 0)
        {
            // Discovery reads the newest days; the sweep's own window stays deferred.
            FetchedDates(edgarClient).Should().OnlyContain(d => d > today.AddDays(-15));
            await using var first = _fixture.CreateDbContext();
            (
                await first
                    .Set<HoldingsImportFailure>()
                    .CountAsync(r => r.NextAttemptAt > DateTime.UtcNow)
            )
                .Should()
                .Be(10);
            (await SweepState(first)).SweptThrough.Should().Be(new DateOnly(2020, 1, 1));
            await worker.InvokeWait(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            await worker.InvokeDoWork(CancellationToken.None);
            await worker.InvokeWait(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        }

        await using var verify = _fixture.CreateDbContext();
        var state = await SweepState(verify);
        if (concurrentReset)
        {
            state.SweptThrough.Should().Be(today.AddDays(-90));
            (await verify.Set<ProcessedFiling>().CountAsync()).Should().Be(0);
            logger.Messages.Should().Contain(m => m.Contains("replay remains pending"));
        }
        else
        {
            var start =
                pendingFailures > 0
                    ? new DateOnly(2020, 1, 1)
                    : today.AddDays(
                        -(Holdings13FRealtimeWorker.EffectiveMinLookback(today, 7) - 1)
                    );
            state
                .SweptThrough.Should()
                .Be(Holdings13FRealtimeWorker.ComputeWindowEnd(today, start));
            var fetchedDates = FetchedDates(edgarClient)
                .Where(d => d <= state.SweptThrough)
                .ToList();
            fetchedDates.Count.Should().BeLessThanOrEqualTo(15);
            fetchedDates.Min().Should().Be(start);
            logger
                .Messages.Should()
                .Contain(m => m.Contains("13F real-time ingestion cycle complete"));
        }
    }

    /// <summary>
    /// A CUSIP rescan queues thousands of stored filings for an ordered replay and rewinds the
    /// sweep. While that drains, a filing filed today must still be queued ahead of the replays,
    /// and the replays must not hold the sweep back.
    /// </summary>
    [Fact]
    public async Task DoWork_RewoundSweepWithDueReplays_QueuesNewFilingsAndKeepsSweeping()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var rewound = today.AddDays(-60);
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Set<RealtimeSweepState>()
                .Add(
                    new RealtimeSweepState
                    {
                        WorkerName = Holdings13FRealtimeWorker.WorkerStateName,
                        SweptThrough = rewound,
                    }
                );
            // Imported before the rewind: its rows are stored, only its ledger row is gone.
            var issuer = new Equibles.CommonStocks.Data.Models.EquityIssuer { Name = "Issuer" };
            var holder = new InstitutionalHolder { Cik = "8888", Name = "Manager" };
            seed.AddRange(issuer, holder);
            seed.Add(
                new InstitutionalHolding
                {
                    EquityIssuerId = issuer.Id,
                    InstitutionalHolderId = holder.Id,
                    ReportDate = new DateOnly(2026, 6, 30),
                    FilingDate = today,
                    FilingType = FilingType.Form13F,
                    AccessionNumber = "stored-before-rewind",
                    Shares = 17,
                }
            );
            await seed.SaveChangesAsync();
            var failures = new HoldingsImportFailureRepository(seed);
            for (var i = 0; i < 25; i++)
                await failures.EnqueueRecovery(
                    $"stored-{i}",
                    $"{1000 + i}",
                    rewound.AddDays(-30),
                    CancellationToken.None,
                    supersedesActiveAttempt: true,
                    reason: HoldingsImportFailureReason.StoredReplay
                );
        }
        var edgarClient = Substitute.For<ISecEdgarClient>();
        edgarClient
            .GetCompanyFilings(Arg.Any<string>(), null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns([]);
        edgarClient
            .FilingExists(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        edgarClient
            .GetDailyIndex(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                call.Arg<DateOnly>() == today
                    ?
                    [
                        new EdgarDailyIndexEntry
                        {
                            Cik = "0000009999",
                            AccessionNumber = "filed-today",
                            DateFiled = today,
                            FormType = "13F-HR",
                        },
                        new EdgarDailyIndexEntry
                        {
                            Cik = "0000008888",
                            AccessionNumber = "stored-before-rewind",
                            DateFiled = today,
                            FormType = "13F-HR",
                        },
                    ]
                    : new List<EdgarDailyIndexEntry>()
            );
        var worker = Worker(edgarClient, new CapturingLogger<Holdings13FRealtimeWorker>());

        await worker.InvokeDoWork(CancellationToken.None);

        await using (var first = _fixture.CreateDbContext())
        {
            var queued = await first
                .Set<HoldingsImportFailure>()
                .SingleAsync(r => r.AccessionNumber == "filed-today");
            queued.Reason.Should().Be(HoldingsImportFailureReason.PendingRecovery);
            queued.Cik.Should().Be("9999");
            // The stored filing stays with the rewound sweep, which re-applies it in order.
            (
                await first
                    .Set<HoldingsImportFailure>()
                    .CountAsync(r => r.Reason != HoldingsImportFailureReason.StoredReplay)
            )
                .Should()
                .Be(1);
            (
                await first
                    .Set<RealtimeSweepState>()
                    .SingleAsync(s => s.WorkerName == HoldingsImportCoverage.DiscoveryWorkerName)
            )
                .SweptThrough.Should()
                .Be(today);
            // The filing queued this cycle is due, so the sweep waits for its recovery.
            (await SweepState(first))
                .SweptThrough.Should()
                .Be(rewound);
        }

        await worker.InvokeDoWork(CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        var now = DateTime.UtcNow;
        (
            await verify
                .Set<HoldingsImportFailure>()
                .SingleAsync(r => r.AccessionNumber == "filed-today")
        )
            .NextAttemptAt.Should()
            .BeAfter(now, "a filing not stored yet is recovered before the stored replays");
        (
            await verify
                .Set<HoldingsImportFailure>()
                .CountAsync(r =>
                    r.Reason == HoldingsImportFailureReason.StoredReplay && r.NextAttemptAt <= now
                )
        )
            .Should()
            .BeGreaterThan(0);
        (await SweepState(verify))
            .SweptThrough.Should()
            .Be(
                Holdings13FRealtimeWorker.ComputeWindowEnd(today, rewound),
                "stored replays still due must not defer the sweep"
            );
    }

    /// <summary>
    /// A 13F the latest-filings feed lists is queued and wakes the worker at once. That cycle only
    /// recovers: it reads no daily index, and when SEC's filing list does not carry the filing yet
    /// it retries in minutes while the sweep stays owed at its own time.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoWork_FeedFiling_WakesARecoveryOnlyCycleUnlessTheSweepIsDue(bool sweepDue)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Set<RealtimeSweepState>()
                .Add(
                    new RealtimeSweepState
                    {
                        WorkerName = Holdings13FRealtimeWorker.WorkerStateName,
                        SweptThrough = today,
                    }
                );
            await seed.SaveChangesAsync();
        }
        var edgarClient = Substitute.For<ISecEdgarClient>();
        // SEC's list of the filer's filings lags the feed; the filing itself is published.
        edgarClient
            .GetCompanyFilings(Arg.Any<string>(), null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns([]);
        edgarClient
            .FilingExists(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        edgarClient
            .GetDailyIndex(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new List<EdgarDailyIndexEntry>());
        var signal = new HoldingsRealtimeReplaySignal();
        var worker = Worker(
            edgarClient,
            new CapturingLogger<Holdings13FRealtimeWorker>(),
            signal,
            out var scopes
        );
        // The worker's first cycle always sweeps; the feed reaches a worker that already has.
        await worker.InvokeDoWork(CancellationToken.None);
        // Swept recently: the next sweep is owed in 15 seconds. Overdue: it was owed an hour ago.
        var sweptAt = sweepDue
            ? DateTime.UtcNow.AddHours(-7)
            : DateTime.UtcNow.AddHours(-6).AddSeconds(15);
        await using (var aged = _fixture.CreateDbContext())
            await aged.Set<RealtimeSweepState>()
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdatedAt, sweptAt));
        edgarClient.ClearReceivedCalls();
        var ingestion = (Realtime13FIngestionService)
            scopes.CreateScope().ServiceProvider.GetService(typeof(Realtime13FIngestionService));
        var sink = new Recent13FFilingSink(ingestion, signal);

        await sink.Offer(
            [
                new EdgarRecentFilingEntry
                {
                    Cik = "0000009999",
                    FormType = "13F-HR",
                    AccessionNumber = "0000009999-26-000001",
                    Updated = DateTimeOffset.UtcNow,
                },
                new EdgarRecentFilingEntry
                {
                    Cik = "0000007777",
                    FormType = "8-K",
                    AccessionNumber = "0000007777-26-000002",
                    Updated = DateTimeOffset.UtcNow,
                },
            ],
            CancellationToken.None
        );

        // The queued filing ends a wait that would otherwise last the whole sweep interval.
        await worker.InvokeWait(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await worker.InvokeDoWork(CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        var queued = await verify.Set<HoldingsImportFailure>().SingleAsync();
        queued.AccessionNumber.Should().Be("0000009999-26-000001");
        queued.Cik.Should().Be("9999");
        queued.Reason.Should().Be(HoldingsImportFailureReason.PendingRecovery);
        queued.ResolvedAt.Should().BeNull();
        queued
            .NextAttemptAt.Should()
            .BeCloseTo(
                DateTime.UtcNow + HoldingsImportRecoveryService.ListingLagRetry,
                TimeSpan.FromMinutes(1)
            );
        if (sweepDue)
        {
            FetchedDates(edgarClient).Should().NotBeEmpty();
            (await SweepState(verify)).UpdatedAt.Should().BeAfter(sweptAt.AddHours(1));
        }
        else
        {
            FetchedDates(edgarClient).Should().BeEmpty();
            (await SweepState(verify))
                .UpdatedAt.Should()
                .BeCloseTo(sweptAt, TimeSpan.FromSeconds(1));
            // The retry minutes later is a timer wake: it recovers again and still reads no index.
            await using (var due = _fixture.CreateDbContext())
                await due.Set<HoldingsImportFailure>()
                    .ExecuteUpdateAsync(s =>
                        s.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1))
                    );
            await worker.InvokeDoWork(CancellationToken.None);
            FetchedDates(edgarClient).Should().BeEmpty();
            await edgarClient
                .Received(2)
                .GetCompanyFilings("9999", null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>());
            // The sweep owed in seconds ends the next wait, not the filing's retry minutes away.
            await worker.InvokeWait(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(45));
        }
    }

    [Fact]
    public async Task WaitForNextCycle_FilingQueuedWithoutASignal_IsRecoveredWithoutASweep()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await SeedSweep(today);
        var edgarClient = EmptyEdgar();
        var worker = Worker(edgarClient, new CapturingLogger<Holdings13FRealtimeWorker>());
        worker.Recheck = TimeSpan.FromMilliseconds(200);
        // The first cycle always sweeps, so a second sweep would show.
        await worker.InvokeDoWork(CancellationToken.None);
        edgarClient.ClearReceivedCalls();
        var waiting = worker.InvokeWait(CancellationToken.None);
        waiting.IsCompleted.Should().BeFalse();

        await using (var queue = _fixture.CreateDbContext())
            await new HoldingsImportFailureRepository(queue).EnqueueRecovery(
                "0000009999-26-000001",
                "9999",
                today,
                CancellationToken.None
            );

        await waiting.WaitAsync(TimeSpan.FromSeconds(30));
        await worker.InvokeDoWork(CancellationToken.None);
        await using var verify = _fixture.CreateDbContext();
        (await verify.Set<HoldingsImportFailure>().SingleAsync()).ResolvedAt.Should().NotBeNull();
        FetchedDates(edgarClient).Should().BeEmpty();
    }

    [Fact]
    public async Task WaitForNextCycle_NothingDue_LastsItsInterval()
    {
        var now = DateTime.UtcNow;
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.AddRange(
                Failure("resolved", now.AddHours(-1), resolvedAt: now),
                Failure("due later", now.AddHours(1), resolvedAt: null)
            );
            await seed.SaveChangesAsync();
        }
        var logger = new CapturingLogger<Holdings13FRealtimeWorker>();
        var worker = Worker(EmptyEdgar(), logger);
        worker.Recheck = TimeSpan.FromMilliseconds(100);
        var interval = TimeSpan.FromSeconds(3);
        var elapsed = Stopwatch.StartNew();

        await worker.InvokeWait(interval).WaitAsync(TimeSpan.FromSeconds(30));

        elapsed.Elapsed.Should().BeGreaterThan(interval - TimeSpan.FromMilliseconds(100));
        logger.Messages.Should().BeEmpty("the queue was read without a fault");
    }

    [Fact]
    public async Task WaitForNextCycle_QueueCannotBeRead_KeepsWaiting()
    {
        // No repository is registered, so every look at the queue throws.
        await using var services = new ServiceCollection()
            .AddSingleton<HoldingsRealtimeReplaySignal>()
            .BuildServiceProvider();
        var logger = new CapturingLogger<Holdings13FRealtimeWorker>();
        using var worker = Worker(logger, services.GetRequiredService<IServiceScopeFactory>());
        worker.Recheck = TimeSpan.FromMilliseconds(100);
        var interval = TimeSpan.FromSeconds(2);
        var elapsed = Stopwatch.StartNew();

        await worker.InvokeWait(interval).WaitAsync(TimeSpan.FromSeconds(30));

        elapsed.Elapsed.Should().BeGreaterThan(interval - TimeSpan.FromMilliseconds(100));
        logger.Messages.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DoWork_CooledUnstoredBacklogAllowsDailyIndexSweep_WhileDueBacklogDefersIt(
        bool cooled
    )
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var rewound = today.AddDays(-60);
        await using (var seed = _fixture.CreateDbContext())
        {
            seed.Set<RealtimeSweepState>()
                .Add(
                    new RealtimeSweepState
                    {
                        WorkerName = Holdings13FRealtimeWorker.WorkerStateName,
                        SweptThrough = rewound,
                    }
                );
            await seed.SaveChangesAsync();
            var failures = new HoldingsImportFailureRepository(seed);
            var count = cooled ? 1 : 11;
            for (var i = 0; i < count; i++)
                await failures.Record(
                    $"unstored-{i}",
                    $"{2000 + i}",
                    today.AddDays(-2),
                    new DateOnly(2026, 6, 30),
                    HoldingsImportFailureReason.Incomplete,
                    CancellationToken.None
                );
            if (cooled)
                await failures
                    .GetAll()
                    .ExecuteUpdateAsync(s =>
                        s.SetProperty(r => r.NextAttemptAt, DateTime.UtcNow.AddHours(24))
                    );
        }

        var edgarClient = Substitute.For<ISecEdgarClient>();
        edgarClient
            .GetCompanyFilings(Arg.Any<string>(), null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns([]);
        edgarClient
            .FilingExists(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        edgarClient
            .GetDailyIndex(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new List<EdgarDailyIndexEntry>());

        var logger = new CapturingLogger<Holdings13FRealtimeWorker>();
        var worker = Worker(edgarClient, logger);

        await worker.InvokeDoWork(CancellationToken.None);

        await using var verify = _fixture.CreateDbContext();
        var state = await SweepState(verify);
        if (cooled)
        {
            state
                .SweptThrough.Should()
                .Be(
                    Holdings13FRealtimeWorker.ComputeWindowEnd(today, rewound),
                    "a cooled unstored backlog is not due and must not block the daily-index sweep"
                );
            logger
                .Messages.Should()
                .Contain(m => m.Contains("13F real-time ingestion cycle complete"));
        }
        else
        {
            state
                .SweptThrough.Should()
                .Be(rewound, "a due unstored backlog defers the daily-index sweep");
            logger
                .Messages.Should()
                .Contain(m =>
                    m.Contains("13F due recovery remains; deferring daily-index catch-up")
                );
        }
    }

    private static HoldingsImportFailure Failure(
        string accession,
        DateTime nextAttemptAt,
        DateTime? resolvedAt
    ) =>
        new()
        {
            AccessionNumber = accession,
            Cik = "9999",
            FirstFailedAt = nextAttemptAt,
            LastAttemptAt = nextAttemptAt,
            NextAttemptAt = nextAttemptAt,
            ResolvedAt = resolvedAt,
        };

    private async Task SeedSweep(DateOnly sweptThrough)
    {
        await using var seed = _fixture.CreateDbContext();
        seed.Add(
            new RealtimeSweepState
            {
                WorkerName = Holdings13FRealtimeWorker.WorkerStateName,
                SweptThrough = sweptThrough,
            }
        );
        await seed.SaveChangesAsync();
    }

    private static ISecEdgarClient EmptyEdgar()
    {
        var edgarClient = Substitute.For<ISecEdgarClient>();
        edgarClient
            .GetCompanyFilings(Arg.Any<string>(), null, Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>())
            .Returns([]);
        edgarClient
            .GetDailyIndex(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new List<EdgarDailyIndexEntry>());
        return edgarClient;
    }

    private TestableHoldings13FRealtimeWorker Worker(
        ISecEdgarClient edgarClient,
        CapturingLogger<Holdings13FRealtimeWorker> logger
    ) => Worker(edgarClient, logger, null, out _);

    private TestableHoldings13FRealtimeWorker Worker(
        ISecEdgarClient edgarClient,
        CapturingLogger<Holdings13FRealtimeWorker> logger,
        HoldingsRealtimeReplaySignal signal,
        out IServiceScopeFactory scopes,
        WorkerCycleGate gate = null
    )
    {
        IServiceScopeFactory scopeFactory = null!;
        scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopes = scopeFactory;
        scopeFactory
            .CreateScope()
            .Returns(_ =>
            {
                var ctx = _fixture.CreateDbContext();
                _contexts.Add(ctx);
                var sp = Substitute.For<IServiceProvider>();
                sp.GetService(typeof(WorkerCycleGate)).Returns(gate);
                sp.GetService(typeof(EquiblesFinancialDbContext)).Returns(ctx);
                sp.GetService(typeof(ProcessedDataSetRepository))
                    .Returns(new ProcessedDataSetRepository(ctx));
                sp.GetService(typeof(ProcessedFilingRepository))
                    .Returns(new ProcessedFilingRepository(ctx));
                sp.GetService(typeof(HoldingsImportFailureRepository))
                    .Returns(new HoldingsImportFailureRepository(ctx));
                sp.GetService(typeof(InstitutionalHoldingRepository))
                    .Returns(new InstitutionalHoldingRepository(ctx));
                sp.GetService(typeof(RealtimeSweepStateRepository))
                    .Returns(new RealtimeSweepStateRepository(ctx));
                sp.GetService(typeof(HoldingsRealtimeReplaySignal))
                    .Returns(signal ?? new HoldingsRealtimeReplaySignal());
                var importService = new HoldingsImportService(
                    scopeFactory,
                    Substitute.For<ILogger<HoldingsImportService>>(),
                    Options.Create(new WorkerOptions()),
                    Substitute.For<IStockPriceProvider>(),
                    Substitute.For<MassTransit.IBus>()
                );
                var ingestion = new Realtime13FIngestionService(
                    edgarClient,
                    new Filing13FXmlParser(),
                    new Realtime13FArchiveBuilder(),
                    importService,
                    scopeFactory,
                    Substitute.For<ILogger<Realtime13FIngestionService>>()
                );
                sp.GetService(typeof(Realtime13FIngestionService)).Returns(ingestion);
                sp.GetService(typeof(HoldingsImportRecoveryService))
                    .Returns(
                        new HoldingsImportRecoveryService(
                            new HoldingsImportFailureRepository(ctx),
                            new InstitutionalHoldingRepository(ctx),
                            new RealtimeSweepStateRepository(ctx),
                            edgarClient,
                            ingestion,
                            Substitute.For<ILogger<HoldingsImportRecoveryService>>()
                        )
                    );
                var scope = Substitute.For<IServiceScope>();
                scope.ServiceProvider.Returns(sp);
                return scope;
            });

        return Worker(logger, scopeFactory);
    }

    private static TestableHoldings13FRealtimeWorker Worker(
        CapturingLogger<Holdings13FRealtimeWorker> logger,
        IServiceScopeFactory scopeFactory
    ) =>
        new(
            logger,
            scopeFactory,
            Substitute.For<ErrorReporter>(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new WorkerOptions { MinSyncDate = new DateTime(2024, 1, 1) }),
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string> { ["Sec:ContactEmail"] = "tests@example.com" }
                )
                .Build()
        );

    private static Task<RealtimeSweepState> SweepState(EquiblesFinancialDbContext db) =>
        db.Set<RealtimeSweepState>()
            .SingleAsync(s => s.WorkerName == Holdings13FRealtimeWorker.WorkerStateName);

    private static List<DateOnly> FetchedDates(ISecEdgarClient edgarClient) =>
        edgarClient
            .ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ISecEdgarClient.GetDailyIndex))
            .Select(c => (DateOnly)c.GetArguments()[0])
            .ToList();
}
