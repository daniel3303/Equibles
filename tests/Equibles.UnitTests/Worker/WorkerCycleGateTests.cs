using Equibles.Worker;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Equibles.UnitTests.Worker;

public class WorkerCycleGateTests
{
    private static WorkerCycleGate CreateGate(
        int maxConcurrentCycles = 0,
        int startupPaceIntervalMs = 0,
        TimeProvider timeProvider = null
    ) =>
        new(
            Options.Create(
                new WorkerCycleGateOptions
                {
                    MaxConcurrentCycles = maxConcurrentCycles,
                    StartupPaceIntervalMilliseconds = startupPaceIntervalMs,
                }
            ),
            timeProvider
        );

    [Fact]
    public async Task Acquire_MaxConcurrentCyclesConfigured_CapsSimultaneousPermitsAndAdmitsWaitingCallerOnDispose()
    {
        using var gate = CreateGate(maxConcurrentCycles: 2);

        using var first = await gate.Acquire(CancellationToken.None);
        var second = await gate.Acquire(CancellationToken.None);

        var thirdTask = gate.Acquire(CancellationToken.None).AsTask();
        thirdTask.IsCompleted.Should().BeFalse();

        second.Dispose();

        using var third = await thirdTask.WaitAsync(TimeSpan.FromSeconds(10));
        var fourthTask = gate.Acquire(CancellationToken.None).AsTask();
        fourthTask.IsCompleted.Should().BeFalse();

        first.Dispose();
        using var fourth = await fourthTask.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Acquire_PermitDisposedMultipleTimes_ReleasesOnlyOneSlot()
    {
        using var gate = CreateGate(maxConcurrentCycles: 1);

        var first = await gate.Acquire(CancellationToken.None);
        first.Dispose();
        first.Dispose();

        using var second = await gate.Acquire(CancellationToken.None);
        var thirdTask = gate.Acquire(CancellationToken.None).AsTask();

        thirdTask.IsCompleted.Should().BeFalse();

        second.Dispose();
        using var third = await thirdTask.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Acquire_CancelledWhileQueued_ThrowsOperationCanceledAndPreservesCapacity()
    {
        using var gate = CreateGate(maxConcurrentCycles: 1);
        var first = await gate.Acquire(CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var queued = gate.Acquire(cts.Token).AsTask();
        queued.IsCompleted.Should().BeFalse();

        await cts.CancelAsync();
        await queued.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>();

        // Releasing the original holder must admit exactly one new caller, proving cancellation did not leak or over-release.
        first.Dispose();
        using var next = await gate.Acquire(CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10));
        var extra = gate.Acquire(CancellationToken.None).AsTask();
        extra.IsCompleted.Should().BeFalse();

        next.Dispose();
        using var admitted = await extra.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Acquire_ZeroOrNegativeLimit_CompletesSynchronouslyWithSharedNoOpPermit(
        int maxConcurrentCycles
    )
    {
        using var gate = CreateGate(maxConcurrentCycles: maxConcurrentCycles);

        var first = gate.Acquire(CancellationToken.None);
        var second = gate.Acquire(CancellationToken.None);

        first.IsCompletedSuccessfully.Should().BeTrue();
        second.IsCompletedSuccessfully.Should().BeTrue();
        var permit1 = await first;
        var permit2 = await second;
        permit1.Should().BeSameAs(permit2);
        permit1.Dispose();
        permit1.Dispose();
    }

    [Fact]
    public void TryAcquire_FullGateReturnsFalseImmediatelyAndAdmitsAfterRelease()
    {
        using var gate = CreateGate(maxConcurrentCycles: 1);

        gate.TryAcquire(out var first).Should().BeTrue();
        gate.TryAcquire(out var rejected).Should().BeFalse();
        rejected.Dispose();

        first.Dispose();

        gate.TryAcquire(out var second).Should().BeTrue();
        second.Dispose();
    }

    [Fact]
    public async Task PaceStartup_ConsecutiveCallers_SpacesAdmissionsByIntervalWithoutBlockingIdleGap()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        using var gate = CreateGate(startupPaceIntervalMs: 250, timeProvider: clock);

        // First caller proceeds immediately and sets the next admission window to T+250ms.
        var first = gate.PaceStartup(CancellationToken.None);
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        var second = gate.PaceStartup(CancellationToken.None);
        var third = gate.PaceStartup(CancellationToken.None);
        await YieldPendingContinuations();
        second.IsCompleted.Should().BeFalse();
        third.IsCompleted.Should().BeFalse();

        clock.Advance(TimeSpan.FromMilliseconds(249));
        await YieldPendingContinuations();
        second.IsCompleted.Should().BeFalse();

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await YieldPendingContinuations();
        third.IsCompleted.Should().BeFalse();

        clock.Advance(TimeSpan.FromMilliseconds(250));
        await third.WaitAsync(TimeSpan.FromSeconds(10));

        // After a quiet gap past the next allowed timestamp, a caller proceeds without delay.
        clock.Advance(TimeSpan.FromSeconds(5));
        await gate.PaceStartup(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-50)]
    public void PaceStartup_ZeroOrNegativeInterval_CompletesSynchronously(int intervalMs)
    {
        using var gate = CreateGate(startupPaceIntervalMs: intervalMs);

        var task = gate.PaceStartup(CancellationToken.None);

        task.IsCompletedSuccessfully.Should().BeTrue();
    }

    private static async Task YieldPendingContinuations()
    {
        for (var i = 0; i < 5; i++)
        {
            await Task.Yield();
        }
    }
}
