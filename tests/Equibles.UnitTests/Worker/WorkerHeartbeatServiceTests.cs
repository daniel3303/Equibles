using Equibles.Worker.Host;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Equibles.UnitTests.Worker;

public class WorkerHeartbeatServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        $"worker-heartbeat-{Guid.NewGuid():N}"
    );
    private readonly string _path;

    public WorkerHeartbeatServiceTests()
    {
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "worker-heartbeat");
    }

    [Fact]
    public async Task ExecuteAsync_IdleProcess_AdvancesMonotonicCounterWithPid()
    {
        var clock = new FakeTimeProvider();
        var gcPause = new FakeGcPauseDuration();
        using var service = CreateService(clock, gcPause);

        await service.StartAsync(CancellationToken.None);
        await WaitForCounter(1);
        var first = ReadHeartbeat();
        first.Pid.Should().Be(Environment.ProcessId);
        first.Counter.Should().Be(1);

        clock.Advance(TimeSpan.FromSeconds(15));
        await WaitForCounter(2);
        var second = ReadHeartbeat();
        second.Pid.Should().Be(Environment.ProcessId);
        second.Counter.Should().Be(2);

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_GcPauseDeltaExceedsEightyPercentOfInterval_SkipsHeartbeatWrite()
    {
        var clock = new FakeTimeProvider();
        var gcPause = new FakeGcPauseDuration();
        using var service = CreateService(clock, gcPause);

        await service.StartAsync(CancellationToken.None);
        await WaitForCounter(1);

        gcPause.Total = TimeSpan.FromSeconds(13);
        clock.Advance(TimeSpan.FromSeconds(15));
        await gcPause.WaitForSamples(2);
        ReadHeartbeat().Counter.Should().Be(1);

        await service.StopAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ExecuteAsync_NonPositiveInterval_FallsBackWithoutThrowing(int seconds)
    {
        var clock = new FakeTimeProvider();
        var gcPause = new FakeGcPauseDuration();
        using var service = CreateService(clock, gcPause, TimeSpan.FromSeconds(seconds));

        var start = () => service.StartAsync(CancellationToken.None);
        await start.Should().NotThrowAsync();
        await WaitForCounter(1);
        ReadHeartbeat().Pid.Should().Be(Environment.ProcessId);

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_GcPauseDropsBelowThreshold_ResumesHeartbeatWrites()
    {
        var clock = new FakeTimeProvider();
        var gcPause = new FakeGcPauseDuration();
        using var service = CreateService(clock, gcPause);

        await service.StartAsync(CancellationToken.None);
        await WaitForCounter(1);

        gcPause.Total = TimeSpan.FromSeconds(13);
        clock.Advance(TimeSpan.FromSeconds(15));
        await gcPause.WaitForSamples(2);
        ReadHeartbeat().Counter.Should().Be(1);

        gcPause.Total = TimeSpan.FromSeconds(14);
        clock.Advance(TimeSpan.FromSeconds(15));
        await WaitForCounter(2);
        ReadHeartbeat().Counter.Should().Be(2);

        await service.StopAsync(CancellationToken.None);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private WorkerHeartbeatService CreateService(
        FakeTimeProvider clock,
        FakeGcPauseDuration gcPause,
        TimeSpan? interval = null
    ) =>
        new(
            Options.Create(
                new WorkerHeartbeatOptions
                {
                    Interval = interval ?? TimeSpan.FromSeconds(15),
                    Path = _path,
                }
            ),
            clock,
            gcPause,
            NullLogger<WorkerHeartbeatService>.Instance
        );

    private (int Pid, long Counter) ReadHeartbeat()
    {
        var parts = File.ReadAllText(_path).Trim().Split(' ');
        return (int.Parse(parts[0]), long.Parse(parts[1]));
    }

    private async Task WaitForCounter(long counter)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(_path) && ReadHeartbeat().Counter == counter)
            {
                return;
            }

            await Task.Delay(10);
        }

        ReadHeartbeat().Counter.Should().Be(counter);
    }

    private sealed class FakeGcPauseDuration : IGcPauseDuration
    {
        private int _samples;

        public TimeSpan Total { get; set; }

        public TimeSpan GetTotalPauseDuration()
        {
            Interlocked.Increment(ref _samples);
            return Total;
        }

        public async Task WaitForSamples(int samples)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (Volatile.Read(ref _samples) >= samples)
                {
                    return;
                }

                await Task.Delay(10);
            }

            Volatile.Read(ref _samples).Should().BeGreaterThanOrEqualTo(samples);
        }
    }
}
