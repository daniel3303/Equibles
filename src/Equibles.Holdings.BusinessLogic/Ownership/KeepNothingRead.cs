namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// Marks a holder list read that keeps nothing it read: it neither serves nor stores the cached
/// list, the change-gated memo entries or the source rows memo. The mark rides the read's async
/// flow, so the parts it runs side by side on other threads carry it too.
/// </summary>
internal static class KeepNothingRead
{
    private static readonly AsyncLocal<bool> Marked = new();

    public static bool Active => Marked.Value;

    /// <summary>Runs <paramref name="read"/> under the mark; the caller's own flow stays unmarked.</summary>
    public static async Task<T> Run<T>(Func<Task<T>> read)
    {
        // A value an async method sets never flows back to its caller.
        Marked.Value = true;
        return await read();
    }
}
