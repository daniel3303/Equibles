extern alias WorkerHost;

using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using WorkerHost::Equibles.Worker.Host;

namespace Equibles.IntegrationTests.Worker;

public class WorkerHostCycleGateTests
{
    [Fact]
    public async Task Create_DefaultConfiguration_LimitsHeavyCyclesAndPacesStartup()
    {
        var clock = new FakeTimeProvider();
        var builder = WorkerHostBuilder.Create(HostArguments());
        builder.Services.AddSingleton<TimeProvider>(clock);
        using var host = builder.Build();
        var gate = host.Services.GetRequiredService<WorkerCycleGate>();

        using var first = await gate.Acquire(CancellationToken.None);
        using var second = await gate.Acquire(CancellationToken.None);
        using var third = await gate.Acquire(CancellationToken.None);
        var fourth = gate.Acquire(CancellationToken.None).AsTask();
        fourth.IsCompleted.Should().BeFalse();
        third.Dispose();
        using var admitted = await fourth.WaitAsync(TimeSpan.FromSeconds(10));

        await gate.PaceStartup(CancellationToken.None);
        var paced = gate.PaceStartup(CancellationToken.None);
        clock.Advance(TimeSpan.FromMilliseconds(2999));
        paced.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await paced.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Create_ExplicitZeroLimits_AdmitsWithoutWaitingOrPacing()
    {
        using var host = WorkerHostBuilder
            .Create(
                [
                    .. HostArguments(),
                    "--WorkerCycleGate:MaxConcurrentCycles=0",
                    "--WorkerCycleGate:StartupPaceIntervalMilliseconds=0",
                ]
            )
            .Build();
        var gate = host.Services.GetRequiredService<WorkerCycleGate>();

        var requests = Enumerable
            .Range(0, 4)
            .Select(_ => gate.Acquire(CancellationToken.None))
            .ToArray();
        requests.Should().OnlyContain(request => request.IsCompletedSuccessfully);
        foreach (var request in requests)
        {
            using var permit = await request;
        }

        await gate.PaceStartup(CancellationToken.None);
        gate.PaceStartup(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
    }

    private static string[] HostArguments()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Equibles.sln")))
            directory = directory.Parent;
        var root =
            directory?.FullName
            ?? throw new InvalidOperationException("Repository root not found.");
        return ["--contentRoot=" + Path.Combine(root, "src", "Equibles.Worker.Host")];
    }
}
