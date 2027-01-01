using System.Collections.Concurrent;
using Equibles.Core.Contracts;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Sec.HostedService;
using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Worker;

public class WorkerLaneTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Current_TwoWorkersRunningAtOnce_EachSeesOnlyItself()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var bothInside = new Barrier(2);
        using var first = new FirstWorker(scopes, bothInside);
        using var second = new SecondWorker(scopes, bothInside);

        await first.StartAsync(CancellationToken.None);
        await second.StartAsync(CancellationToken.None);
        var seen = await Task.WhenAll(first.Seen, second.Seen).WaitAsync(Deadline);
        await first.StopAsync(CancellationToken.None);
        await second.StopAsync(CancellationToken.None);

        seen[0].Should().OnlyContain(name => name == nameof(FirstWorker)).And.HaveCount(3);
        seen[1].Should().OnlyContain(name => name == nameof(SecondWorker)).And.HaveCount(3);
        WorkerLane.Current.Should().BeNull("a worker's name must not reach whoever started it");
    }

    [Fact]
    public async Task Current_FundSeriesRefreshWorker_IsItsClassName()
    {
        using var worker = new FundSeriesProbe();

        await worker.StartAsync(CancellationToken.None);
        var seen = await worker.Seen.Task.WaitAsync(Deadline);
        await worker.StopAsync(CancellationToken.None);

        seen.Should().Be(nameof(FundSeriesProbe));
        WorkerLane.Current.Should().BeNull();
    }

    [Fact]
    public void Enter_NestedScopes_RestoresPreviousNameAndStoppingTokenOnDispose()
    {
        using var outerCts = new CancellationTokenSource();
        using var innerCts = new CancellationTokenSource();

        WorkerLane.Current.Should().BeNull();
        WorkerLane.StoppingToken.Should().Be(CancellationToken.None);

        using (WorkerLane.Enter(typeof(FirstWorker), outerCts.Token))
        {
            WorkerLane.Current.Should().Be(nameof(FirstWorker));
            WorkerLane.StoppingToken.Should().Be(outerCts.Token);

            using (WorkerLane.Enter(typeof(SecondWorker), innerCts.Token))
            {
                WorkerLane.Current.Should().Be(nameof(SecondWorker));
                WorkerLane.StoppingToken.Should().Be(innerCts.Token);
            }

            WorkerLane.Current.Should().Be(nameof(FirstWorker));
            WorkerLane.StoppingToken.Should().Be(outerCts.Token);
        }

        WorkerLane.Current.Should().BeNull();
        WorkerLane.StoppingToken.Should().Be(CancellationToken.None);
    }

    private abstract class LaneWorker(IServiceScopeFactory scopes, Barrier bothInside)
        : BaseScraperWorker(
            NullLogger.Instance,
            scopes,
            new ErrorReporter(scopes, NullLogger<ErrorReporter>.Instance)
        )
    {
        private readonly TaskCompletionSource<IReadOnlyCollection<string>> _seen = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task<IReadOnlyCollection<string>> Seen => _seen.Task;
        protected override string WorkerName => GetType().Name;
        protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);
        protected override ErrorSource ErrorSource => ErrorSource.Other;

        protected override async Task DoWork(CancellationToken stoppingToken)
        {
            var names = new ConcurrentQueue<string>();
            // Both workers are past their own Enter before either reads its name.
            await Task.Run(() => bothInside.SignalAndWait(Deadline), stoppingToken);
            names.Enqueue(WorkerLane.Current);
            await Task.WhenAll(
                Task.Run(() => names.Enqueue(WorkerLane.Current), stoppingToken),
                Task.Run(() => names.Enqueue(WorkerLane.Current), stoppingToken)
            );
            _seen.TrySetResult(names);
        }
    }

    private sealed class FirstWorker(IServiceScopeFactory scopes, Barrier bothInside)
        : LaneWorker(scopes, bothInside);

    private sealed class SecondWorker(IServiceScopeFactory scopes, Barrier bothInside)
        : LaneWorker(scopes, bothInside);

    private sealed class FundSeriesProbe()
        : FundSeriesRefreshWorker(null, NullLogger<FundSeriesRefreshWorker>.Instance)
    {
        public TaskCompletionSource<string> Seen { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Read inside the running worker, which then waits here until it is stopped.
        protected override TimeSpan StartupDelay
        {
            get
            {
                Seen.TrySetResult(WorkerLane.Current);
                return TimeSpan.FromHours(1);
            }
        }
    }
}
