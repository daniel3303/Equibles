namespace Equibles.Web.Services;

/// <summary>
/// Reads one figure for a page that must render while the database is slow or failing: a read that
/// fails or passes its time limit yields the default value, so it costs its own spot, not the page.
/// </summary>
public static class BoundedRead
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    public static async Task<T> OrDefault<T>(
        string name,
        Func<CancellationToken, Task<T>> read,
        TimeSpan timeout,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await read(limit.Token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not read {Name} for the page", name);
            return default;
        }
    }
}
