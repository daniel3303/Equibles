namespace Equibles.Core.Contracts;

/// <summary>
/// The background worker the current work belongs to, so a layer below it, such as an outgoing HTTP
/// handler, can attribute a request without every caller passing its name.
/// </summary>
public static class WorkerLane
{
    private static readonly AsyncLocal<string> Ambient = new();
    private static readonly AsyncLocal<CancellationToken> AmbientStoppingToken = new();

    /// <summary>The worker's class name, or null outside a background worker.</summary>
    public static string Current => Ambient.Value;

    /// <summary>
    /// The worker's linked stopping token, or <see cref="CancellationToken.None"/> outside a
    /// background worker.
    /// </summary>
    public static CancellationToken StoppingToken => AmbientStoppingToken.Value;

    /// <summary>
    /// Call it first in the worker's async <c>ExecuteAsync</c>: the name flows into everything started
    /// there and ends with that method.
    /// </summary>
    public static void Enter(Type worker)
    {
        Ambient.Value = worker.Name;
        AmbientStoppingToken.Value = CancellationToken.None;
    }

    /// <summary>
    /// Call it first in the worker's async <c>ExecuteAsync</c>: both the worker name and its linked
    /// stopping token flow into everything started there and are restored when the returned scope is
    /// disposed.
    /// </summary>
    public static IDisposable Enter(Type worker, CancellationToken stoppingToken)
    {
        var previousName = Ambient.Value;
        var previousStoppingToken = AmbientStoppingToken.Value;
        Ambient.Value = worker.Name;
        AmbientStoppingToken.Value = stoppingToken;
        return new Scope(previousName, previousStoppingToken);
    }

    private sealed class Scope(string previousName, CancellationToken previousStoppingToken)
        : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Ambient.Value = previousName;
            AmbientStoppingToken.Value = previousStoppingToken;
        }
    }
}
