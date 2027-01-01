using System.Diagnostics;
using System.Net;
using System.Text;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>
/// The web host as its container runs it: a process of its own, so a test can read its exit code
/// and kill it, and it loads only its own assemblies.
/// </summary>
internal sealed class WebHostProcess : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    private readonly StringBuilder _output = new();
    private readonly Process _process;
    private readonly string _keysDirectory = Path.Combine(
        Path.GetTempPath(),
        $"equibles-host-keys-{Guid.NewGuid():N}"
    );

    public int Port { get; }

    public string Output
    {
        get
        {
            lock (_output)
            {
                return _output.ToString();
            }
        }
    }

    private WebHostProcess(
        string connectionString,
        int port,
        string[] arguments,
        Dictionary<string, string> settings
    )
    {
        Port = port;
        var directory = WebBinaries();
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(directory, "Equibles.Web.dll"));
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        start.Environment["ConnectionStrings__DefaultConnection"] = connectionString;
        start.Environment["ConnectionStrings__TransportConnection"] = connectionString;
        start.Environment["MassTransit__RunMigration"] = "true";
        start.Environment["DataProtection__KeysDirectory"] = _keysDirectory;
        start.Environment["CheckForUpdates"] = "false";
        foreach (var (name, value) in settings ?? [])
        {
            start.Environment[name] = value;
        }

        _process = new Process { StartInfo = start };
        _process.OutputDataReceived += (_, line) => Append(line.Data);
        _process.ErrorDataReceived += (_, line) => Append(line.Data);
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public static WebHostProcess Migrate(
        string connectionString,
        int port,
        Dictionary<string, string> settings = null
    ) => new(connectionString, port, ["--migrate"], settings);

    public static WebHostProcess Serve(
        string connectionString,
        int port,
        Dictionary<string, string> settings = null
    ) => new(connectionString, port, [], settings);

    public async Task<int> WaitForExit()
    {
        using var timeout = new CancellationTokenSource(Patience);
        await _process.WaitForExitAsync(timeout.Token);
        return _process.ExitCode;
    }

    public async Task WaitForOutput(string text)
    {
        var waited = Stopwatch.StartNew();
        while (!Output.Contains(text, StringComparison.Ordinal))
        {
            if (_process.HasExited || waited.Elapsed > Patience)
                throw new InvalidOperationException($"Never wrote '{text}':\n{Output}");
            await Task.Delay(100);
        }
    }

    public async Task WaitUntilHealthy()
    {
        using var client = new HttpClient();
        var waited = Stopwatch.StartNew();
        while (!await IsHealthy(client))
        {
            if (_process.HasExited || waited.Elapsed > Patience)
                throw new InvalidOperationException($"Never became healthy:\n{Output}");
            await Task.Delay(200);
        }
    }

    // SIGKILL, so nothing in the process gets to tell the database that it is leaving.
    public async Task Kill()
    {
        _process.Kill();
        await _process.WaitForExitAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
            await Kill();
        _process.Dispose();
        if (Directory.Exists(_keysDirectory))
            Directory.Delete(_keysDirectory, recursive: true);
    }

    private async Task<bool> IsHealthy(HttpClient client)
    {
        try
        {
            using var response = await client.GetAsync($"http://127.0.0.1:{Port}/healthz");
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private void Append(string line)
    {
        lock (_output)
        {
            _output.AppendLine(line);
        }
    }

    // The host's own output folder: this test's folder also holds the test assemblies, whose
    // module mappings the host would load and then find its model changed.
    private static string WebBinaries()
    {
        var target = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = target.Parent;
        var root = configuration.Parent.Parent.Parent.Parent;
        return Path.Combine(
            root.FullName,
            "src",
            "Equibles.Web",
            "bin",
            configuration.Name,
            target.Name
        );
    }
}
