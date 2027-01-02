using System.Diagnostics;

namespace Equibles.IntegrationTests.Deployment;

public class WorkerHealthcheckScriptTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        $"worker-healthcheck-{Guid.NewGuid():N}"
    );
    private readonly string _heartbeat;
    private readonly string _state;
    private readonly string _script;

    public WorkerHealthcheckScriptTests()
    {
        Directory.CreateDirectory(_directory);
        _heartbeat = Path.Combine(_directory, "worker-heartbeat");
        _state = Path.Combine(_directory, "worker-healthcheck.state");
        _script = Path.Combine(RepositoryRoot(), "src/Equibles.Worker.Host/worker-healthcheck.sh");
    }

    [Fact]
    public async Task Probe_MissingHeartbeatFile_ExitsUnhealthyAndNeverKills()
    {
        using var target = StartSleep();
        File.WriteAllText(_state, $"{target.Id} 7 3\n");

        var result = await Probe(staleProbes: 1);

        result.ExitCode.Should().Be(1);
        target.HasExited.Should().BeFalse();
        File.Exists(_state).Should().BeFalse();
    }

    [Theory]
    [InlineData("{0} 7 garbage")]
    [InlineData("00 7")]
    [InlineData("1 7")]
    public async Task Probe_MalformedHeartbeat_ExitsUnhealthyClearsStateAndNeverKills(
        string heartbeat
    )
    {
        using var target = StartSleep();
        File.WriteAllText(_heartbeat, string.Format(heartbeat, target.Id) + "\n");
        File.WriteAllText(_state, $"{target.Id} 7 3\n");

        var result = await Probe(staleProbes: 1);

        result.ExitCode.Should().Be(1);
        target.HasExited.Should().BeFalse();
        File.Exists(_state).Should().BeFalse();
    }

    [Fact]
    public async Task Probe_DecreasingCounter_ResetsUnchangedCountInsteadOfKilling()
    {
        using var target = StartSleep();
        File.WriteAllText(_state, $"{target.Id} 100 19\n");
        WriteHeartbeat(target.Id, 1);

        var result = await Probe(staleProbes: 20);

        result.ExitCode.Should().Be(0);
        ReadState().Should().Be((target.Id, 1L, 0));
        target.HasExited.Should().BeFalse();
    }

    [Fact]
    public async Task Probe_AdvancingCounter_ResetsUnchangedCount()
    {
        using var target = StartSleep();
        WriteHeartbeat(target.Id, 1);
        (await Probe(staleProbes: 5)).ExitCode.Should().Be(0);

        WriteHeartbeat(target.Id, 1);
        (await Probe(staleProbes: 5)).ExitCode.Should().Be(0);
        ReadState().Unchanged.Should().Be(1);

        WriteHeartbeat(target.Id, 2);
        (await Probe(staleProbes: 5)).ExitCode.Should().Be(0);
        ReadState().Should().Be((target.Id, 2L, 0));
        target.HasExited.Should().BeFalse();
    }

    [Fact]
    public async Task Probe_PausedCounterBelowThreshold_StaysHealthy()
    {
        using var target = StartSleep();
        WriteHeartbeat(target.Id, 7);
        (await Probe(staleProbes: 3)).ExitCode.Should().Be(0);

        WriteHeartbeat(target.Id, 7);
        (await Probe(staleProbes: 3)).ExitCode.Should().Be(0);
        (await Probe(staleProbes: 3)).ExitCode.Should().Be(0);

        ReadState().Unchanged.Should().Be(2);
        target.HasExited.Should().BeFalse();
    }

    [Fact]
    public async Task Probe_UnchangedCounterAtThreshold_SendsSigkillAndLogsToStderr()
    {
        using var target = StartSleep();
        WriteHeartbeat(target.Id, 4);
        (await Probe(staleProbes: 2)).ExitCode.Should().Be(0);

        (await Probe(staleProbes: 2)).ExitCode.Should().Be(0);
        var kill = await Probe(staleProbes: 2);

        kill.ExitCode.Should().Be(1);
        kill.Error.Should().Contain("sending SIGKILL");
        kill.Error.Should().Contain($"PID {target.Id}");
        await WaitForExit(target);
        target.HasExited.Should().BeTrue();
        File.Exists(_state).Should().BeFalse();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private async Task<(int ExitCode, string Error)> Probe(int staleProbes)
    {
        var start = new ProcessStartInfo("sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { _script },
        };
        start.Environment["WORKER_HEARTBEAT_PATH"] = _heartbeat;
        start.Environment["WORKER_HEALTHCHECK_STATE_PATH"] = _state;
        start.Environment["WORKER_HEALTHCHECK_STALE_PROBES"] = staleProbes.ToString();

        using var process = Process.Start(start);
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await error);
    }

    private void WriteHeartbeat(int pid, long counter) =>
        File.WriteAllText(_heartbeat, $"{pid} {counter}\n");

    private (int Pid, long Counter, int Unchanged) ReadState()
    {
        var parts = File.ReadAllText(_state).Trim().Split(' ');
        return (int.Parse(parts[0]), long.Parse(parts[1]), int.Parse(parts[2]));
    }

    private static Process StartSleep()
    {
        var process = Process.Start(
            new ProcessStartInfo("sleep")
            {
                ArgumentList = { "60" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
        );
        process.Should().NotBeNull();
        return process;
    }

    private static async Task WaitForExit(Process process)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // The assertion below reports a still-running process.
        }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "docker-compose.yml")))
        {
            directory = directory.Parent;
        }
        return directory.FullName;
    }
}
