using System.Diagnostics;
using System.Text.Json;

namespace Equibles.IntegrationTests.Deployment;

/// <summary>
/// Reads and runs the repository's Compose files with the Docker Compose of this machine. The runs
/// keep every dependency, health check and restart rule of the file and replace only what each
/// container does, so they show who waits for whom without building an image.
/// </summary>
public class ComposeStartOrderTests
{
    private const string Completed = "service_completed_successfully";
    private const string Healthy = "service_healthy";

    // The image the database fixtures already run, for its shell.
    private const string Image = "paradedb/paradedb:0.26.2-pg18";

    [Theory]
    [InlineData]
    [InlineData("docker-compose.embedding.yml")]
    [InlineData("docker-compose.stealth.yml")]
    [InlineData("docker-compose.embedding.yml", "docker-compose.stealth.yml")]
    public async Task ComposeFiles_WithAnyOverride_WaitForTheMigrateService(
        params string[] overrides
    )
    {
        var files = overrides
            .Prepend("docker-compose.yml")
            .SelectMany(file => new[] { "-f", file });

        var (exitCode, output) = await Compose([.. files, "config", "--format", "json"]);

        exitCode.Should().Be(0, output);
        using var configuration = JsonDocument.Parse(output);
        var services = configuration.RootElement.GetProperty("services");
        var migrate = services.GetProperty("migrate");
        migrate.GetProperty("command")[0].GetString().Should().Be("--migrate");
        migrate.GetProperty("restart").GetString().Should().Be("no");
        migrate.GetProperty("healthcheck").GetProperty("disable").GetBoolean().Should().BeTrue();
        services
            .GetProperty("web")
            .GetProperty("environment")
            .GetProperty("DatabaseMigrations__ApplyOnStartup")
            .GetString()
            .Should()
            .Be("false");
        Dependency(services, "migrate", "db").Should().Be(Healthy);
        Dependency(services, "web", "migrate").Should().Be(Completed);
        Dependency(services, "mcp", "migrate").Should().Be(Completed);
        Dependency(services, "worker", "migrate").Should().Be(Completed);
        Dependency(services, "worker", "web").Should().Be(Healthy);
    }

    [Fact]
    public async Task Up_MigrationLongerThanWebMayTakeToTurnHealthy_StartsEveryService()
    {
        await using var stack = new Stack(migrate: "sleep 10", web: "touch /tmp/up; sleep 600");

        var (exitCode, output) = await stack.Up();

        exitCode.Should().Be(0, output);
        (await stack.States())
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, string>
                {
                    ["db"] = "running",
                    ["migrate"] = "exited",
                    ["web"] = "running",
                    ["mcp"] = "running",
                    ["worker"] = "running",
                }
            );
    }

    [Fact]
    public async Task Up_FailingMigration_FailsAndStartsNothingThatDependsOnIt()
    {
        await using var stack = new Stack(migrate: "exit 1", web: "touch /tmp/up; sleep 600");

        var (exitCode, output) = await stack.Up();

        exitCode.Should().NotBe(0);
        output.Should().Contain("migrate");
        var states = await stack.States();
        states["migrate"].Should().Be("exited");
        states
            .Where(service => service.Key is "web" or "mcp" or "worker")
            .Should()
            .OnlyContain(service => service.Value == "created");
    }

    [Fact]
    public async Task Up_WebThatNeverTurnsHealthy_FailsAndLeavesTheWorkerStopped()
    {
        await using var stack = new Stack(migrate: "exit 0", web: "sleep 600");

        var (exitCode, output) = await stack.Up();

        exitCode.Should().NotBe(0);
        output.Should().Contain("unhealthy");
        (await stack.States())["worker"].Should().Be("created");
    }

    private static string Dependency(JsonElement services, string service, string on) =>
        services
            .GetProperty(service)
            .GetProperty("depends_on")
            .GetProperty(on)
            .GetProperty("condition")
            .GetString();

    private static async Task<(int ExitCode, string Output)> Compose(IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo("docker")
        {
            WorkingDirectory = RepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments.Prepend("compose"))
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["SEC_CONTACT_EMAIL"] = "test@example.com";

        using var process = Process.Start(start);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        await process.WaitForExitAsync(timeout.Token);
        // Progress and warnings go to standard error, and would spoil what a caller parses.
        return (
            process.ExitCode,
            process.ExitCode == 0 ? await output : await output + await error
        );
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

    /// <summary>The repository's stack with a shell line in place of each service's program.</summary>
    private sealed class Stack : IAsyncDisposable
    {
        private readonly string _project = $"equibles-test-{Guid.NewGuid():N}";
        private readonly string _programs = Path.Combine(
            Path.GetTempPath(),
            $"equibles-compose-{Guid.NewGuid():N}.yml"
        );

        // Web has about two seconds to turn healthy, far less than the migration takes.
        public Stack(string migrate, string web) =>
            File.WriteAllText(
                _programs,
                $$"""
                x-program: &program
                  image: {{Image}}
                  build: !reset null
                  ports: !reset []
                  volumes: !reset []
                  stop_signal: SIGKILL
                services:
                  db:
                    <<: *program
                    entrypoint: ["sleep", "600"]
                    healthcheck: { test: ["CMD", "true"], interval: 1s, start_period: 0s }
                  migrate:
                    <<: *program
                    entrypoint: ["sh", "-c", "{{migrate}}"]
                  web:
                    <<: *program
                    entrypoint: ["sh", "-c", "{{web}}"]
                    healthcheck:
                      test: ["CMD", "test", "-f", "/tmp/up"]
                      interval: 1s
                      retries: 2
                      start_period: 0s
                  mcp:
                    <<: *program
                    entrypoint: ["sleep", "600"]
                  worker:
                    <<: *program
                    entrypoint: ["sleep", "600"]
                """
            );

        public Task<(int ExitCode, string Output)> Up() => Run("up", "-d");

        public async Task<Dictionary<string, string>> States()
        {
            var (_, output) = await Run("ps", "--all", "--format", "{{.Service}} {{.State}}");
            return output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split(' '))
                .ToDictionary(fields => fields[0], fields => fields[1]);
        }

        public async ValueTask DisposeAsync()
        {
            await Run("down", "--volumes", "--timeout", "0");
            File.Delete(_programs);
        }

        private Task<(int ExitCode, string Output)> Run(params string[] arguments) =>
            Compose(["-p", _project, "-f", "docker-compose.yml", "-f", _programs, .. arguments]);
    }
}
