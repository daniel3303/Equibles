#nullable enable
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Equibles.UnitTests.Worker;

public class BaseScraperWorkerCycleGateTests
{
    private static ServiceProvider BuildProvider(
        int maxConcurrentCycles = 0,
        int startupPaceIntervalMs = 0,
        TimeProvider? timeProvider = null
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton(
            new WorkerCycleGate(
                Options.Create(
                    new WorkerCycleGateOptions
                    {
                        MaxConcurrentCycles = maxConcurrentCycles,
                        StartupPaceIntervalMilliseconds = startupPaceIntervalMs,
                    }
                ),
                timeProvider
            )
        );
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task ExecuteAsync_GatedWorkersExceedCap_EnforcesCapAndReleasesSlotBeforeSleep()
    {
        await using var provider = BuildProvider(maxConcurrentCycles: 2);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var finishFirstCycle = NewSignal();
        var releaseFirstSleep = NewSignal();
        var finishSecondCycle = NewSignal();
        var finishThirdCycle = NewSignal();

        using var first = NewWorker(
            scopeFactory,
            usesCycleGate: true,
            doWork: (_, ct) => finishFirstCycle.Task.WaitAsync(ct),
            waitForNextCycle: (_, ct) => releaseFirstSleep.Task.WaitAsync(ct)
        );
        using var second = NewWorker(
            scopeFactory,
            usesCycleGate: true,
            doWork: (_, ct) => finishSecondCycle.Task.WaitAsync(ct)
        );
        using var third = NewWorker(
            scopeFactory,
            usesCycleGate: true,
            doWork: (_, ct) => finishThirdCycle.Task.WaitAsync(ct)
        );

        await first.StartAsync(CancellationToken.None);
        await second.StartAsync(CancellationToken.None);
        await first.DoWorkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await second.DoWorkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await third.StartAsync(CancellationToken.None);
        await Task.Delay(50);
        third.DoWorkCalls.Should().Be(0, "both cycle slots are occupied");

        // Completing the first worker's DoWork moves it into WaitForNextCycle (held open by
        // releaseFirstSleep); the third worker must enter DoWork immediately while the first sleeps.
        finishFirstCycle.SetResult();
        await first.WaitForNextCycleEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await third.DoWorkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        third.DoWorkCalls.Should().Be(1);

        finishSecondCycle.SetResult();
        finishThirdCycle.SetResult();
        releaseFirstSleep.SetResult();
        await first.StopAsync(CancellationToken.None);
        await second.StopAsync(CancellationToken.None);
        await third.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_UsesCycleGateFalse_RunsImmediatelyWhenAllGateSlotsOccupied()
    {
        await using var provider = BuildProvider(maxConcurrentCycles: 1);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var gate = provider.GetRequiredService<WorkerCycleGate>();

        using var occupied = await gate.Acquire(CancellationToken.None);
        using var ungated = NewWorker(scopeFactory, usesCycleGate: false);

        await ungated.StartAsync(CancellationToken.None);
        await ungated.DoWorkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await ungated.StopAsync(CancellationToken.None);

        ungated.DoWorkCalls.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task ExecuteAsync_SubStepAcquiresCycleGate_RunsFastPreWorkBeforeWaitingOnGate()
    {
        await using var provider = BuildProvider(maxConcurrentCycles: 1);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var gate = provider.GetRequiredService<WorkerCycleGate>();

        var occupied = await gate.Acquire(CancellationToken.None);
        var preWorkRan = NewSignal();
        var subStepRan = NewSignal();

        using var worker = NewWorker(
            scopeFactory,
            usesCycleGate: false,
            doWork: async (w, ct) =>
            {
                preWorkRan.TrySetResult();
                using (await w.CallAcquireCycleGate(ct))
                {
                    subStepRan.TrySetResult();
                }
            }
        );

        await worker.StartAsync(CancellationToken.None);
        await preWorkRan.Task.WaitAsync(TimeSpan.FromSeconds(10));
        subStepRan.Task.IsCompleted.Should().BeFalse();

        occupied.Dispose();
        await subStepRan.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_DoWorkThrows_ReleasesSlotBeforeBackoffSleep()
    {
        await using var provider = BuildProvider(maxConcurrentCycles: 1);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var releaseBackoffWait = NewSignal();

        using var faulting = NewWorker(
            scopeFactory,
            usesCycleGate: true,
            doWork: (_, _) => throw new InvalidOperationException("transient db fault"),
            waitForNextCycle: (_, ct) => releaseBackoffWait.Task.WaitAsync(ct)
        );
        using var waiting = NewWorker(scopeFactory, usesCycleGate: true);

        await faulting.StartAsync(CancellationToken.None);
        await faulting.WaitForNextCycleEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // While faulting is parked in its error-backoff WaitForNextCycle, its slot is already free.
        await waiting.StartAsync(CancellationToken.None);
        await waiting.DoWorkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        waiting.DoWorkCalls.Should().Be(1);

        releaseBackoffWait.SetResult();
        await waiting.StopAsync(CancellationToken.None);
        await faulting.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_DoWorkCancelled_ReleasesSlotOnShutdown()
    {
        await using var provider = BuildProvider(maxConcurrentCycles: 1);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var gate = provider.GetRequiredService<WorkerCycleGate>();

        using var worker = NewWorker(
            scopeFactory,
            usesCycleGate: true,
            doWork: (_, ct) => Task.Delay(Timeout.Infinite, ct)
        );

        await worker.StartAsync(CancellationToken.None);
        await worker.DoWorkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(CancellationToken.None);

        using var reacquired = await gate.Acquire(CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ExecuteAsync_CancelledWhileQueuedForGate_ExitsCleanlyWithoutDoWorkOrCriticalLog()
    {
        await using var provider = BuildProvider(maxConcurrentCycles: 1);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var gate = provider.GetRequiredService<WorkerCycleGate>();
        var logger = Substitute.For<ILogger>();

        using var held = await gate.Acquire(CancellationToken.None);
        using var queued = NewWorker(scopeFactory, usesCycleGate: true, logger: logger);

        await queued.StartAsync(CancellationToken.None);
        await Task.Delay(50);
        await queued.StopAsync(CancellationToken.None);

        queued.DoWorkCalls.Should().Be(0);
        queued.ExecuteTask.Should().NotBeNull();
        queued.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
        logger.DidNotReceiveWithAnyArgs().LogCritical(default);
        logger
            .ReceivedCalls()
            .Should()
            .NotContain(call =>
                call.GetMethodInfo().Name == nameof(ILogger.Log)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Critical
            );
    }

    [Fact]
    public async Task ExecuteAsync_StartupPacing_SpacesLaunchesWithoutHoldingLockAcrossDoWorkAndAllowsOptOut()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        await using var provider = BuildProvider(startupPaceIntervalMs: 500, timeProvider: clock);
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var finishFirstCycle = NewSignal();
        using var firstPaced = NewWorker(
            scopeFactory,
            pacedOnStartup: true,
            doWork: (_, ct) => finishFirstCycle.Task.WaitAsync(ct)
        );
        using var secondPaced = NewWorker(scopeFactory, pacedOnStartup: true);
        using var unpacedRealtime = NewWorker(scopeFactory, pacedOnStartup: false);

        try
        {
            await Task.Run(() => firstPaced.StartAsync(CancellationToken.None));
            await firstPaced.DoWorkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await Task.Run(() => secondPaced.StartAsync(CancellationToken.None));
            await YieldPendingContinuations();
            secondPaced.DoWorkCalls.Should().Be(0, "the 500ms startup pace window has not elapsed");

            // A latency-sensitive worker with PacedOnStartup => false bypasses the startup queue immediately.
            await Task.Run(() => unpacedRealtime.StartAsync(CancellationToken.None));
            await unpacedRealtime.DoWorkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Advancing the clock admits secondPaced EVEN WHILE firstPaced is still blocked inside DoWork,
            // proving PaceStartup released its lock before DoWork started. It keeps advancing, as secondPaced may have
            // read the clock without starting its wait on it yet.
            var secondEntered = secondPaced.DoWorkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            while (!secondEntered.IsCompleted)
            {
                clock.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(10);
            }
            await secondEntered;
            firstPaced.DoWorkCalls.Should().Be(1);
            secondPaced.DoWorkCalls.Should().Be(1);
        }
        finally
        {
            finishFirstCycle.TrySetResult();
            await firstPaced.StopAsync(CancellationToken.None);
            await secondPaced.StopAsync(CancellationToken.None);
            await unpacedRealtime.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecuteAsync_UnregisteredCycleGate_RunsGatedAndPacedWorkerAsNoOp()
    {
        await using var emptyProvider = new ServiceCollection().BuildServiceProvider();
        var scopeFactory = emptyProvider.GetRequiredService<IServiceScopeFactory>();

        using var worker = NewWorker(scopeFactory, usesCycleGate: true, pacedOnStartup: true);

        await worker.StartAsync(CancellationToken.None);
        await worker.DoWorkEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(CancellationToken.None);

        worker.DoWorkCalls.Should().Be(1);
    }

    private static CycleGateTestWorker NewWorker(
        IServiceScopeFactory scopeFactory,
        bool usesCycleGate = false,
        bool pacedOnStartup = false,
        ILogger? logger = null,
        Func<CycleGateTestWorker, CancellationToken, Task>? doWork = null,
        Func<TimeSpan, CancellationToken, Task>? waitForNextCycle = null
    )
    {
        var workerLogger = logger ?? Substitute.For<ILogger>();
        var reporter = new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>());
        return new CycleGateTestWorker(
            workerLogger,
            scopeFactory,
            reporter,
            usesCycleGate,
            pacedOnStartup,
            doWork,
            waitForNextCycle
        );
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task YieldPendingContinuations()
    {
        for (var i = 0; i < 5; i++)
        {
            await Task.Yield();
        }
    }

    private sealed class CycleGateTestWorker : BaseScraperWorker
    {
        private readonly bool _usesCycleGate;
        private readonly bool _pacedOnStartup;
        private readonly Func<CycleGateTestWorker, CancellationToken, Task>? _doWork;
        private readonly Func<TimeSpan, CancellationToken, Task>? _waitForNextCycle;

        protected override string WorkerName => "CycleGateTestWorker";
        protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);
        protected override ErrorSource ErrorSource => ErrorSource.Other;
        protected override bool UsesCycleGate => _usesCycleGate;
        protected override bool PacedOnStartup => _pacedOnStartup;

        public int DoWorkCalls;
        public TaskCompletionSource DoWorkEntered { get; } = NewSignal();
        public TaskCompletionSource WaitForNextCycleEntered { get; } = NewSignal();

        public CycleGateTestWorker(
            ILogger logger,
            IServiceScopeFactory scopeFactory,
            ErrorReporter errorReporter,
            bool usesCycleGate,
            bool pacedOnStartup,
            Func<CycleGateTestWorker, CancellationToken, Task>? doWork,
            Func<TimeSpan, CancellationToken, Task>? waitForNextCycle
        )
            : base(logger, scopeFactory, errorReporter)
        {
            _usesCycleGate = usesCycleGate;
            _pacedOnStartup = pacedOnStartup;
            _doWork = doWork;
            _waitForNextCycle = waitForNextCycle;
        }

        public ValueTask<IDisposable> CallAcquireCycleGate(CancellationToken ct) =>
            AcquireCycleGate(ct);

        protected override Task DoWork(CancellationToken stoppingToken)
        {
            Interlocked.Increment(ref DoWorkCalls);
            DoWorkEntered.TrySetResult();
            return _doWork is null ? Task.CompletedTask : _doWork(this, stoppingToken);
        }

        protected override Task WaitForNextCycle(TimeSpan interval, CancellationToken stoppingToken)
        {
            WaitForNextCycleEntered.TrySetResult();
            return _waitForNextCycle is null
                ? base.WaitForNextCycle(interval, stoppingToken)
                : _waitForNextCycle(interval, stoppingToken);
        }
    }
}
