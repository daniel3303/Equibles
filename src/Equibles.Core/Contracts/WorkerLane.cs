namespace Equibles.Core.Contracts;

/// <summary>
/// The background worker the current work belongs to, so a layer below it, such as an outgoing HTTP
/// handler, can attribute a request without every caller passing its name.
/// </summary>
public static class WorkerLane
{
    private static readonly AsyncLocal<string> Ambient = new();

    /// <summary>The worker's class name, or null outside a background worker.</summary>
    public static string Current => Ambient.Value;

    /// <summary>
    /// Call it first in the worker's async <c>ExecuteAsync</c>: the name flows into everything started
    /// there and ends with that method.
    /// </summary>
    public static void Enter(Type worker) => Ambient.Value = worker.Name;
}
