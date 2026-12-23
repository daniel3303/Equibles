namespace Equibles.Prices.Mcp.Contracts;

/// <summary>
/// Optional settled closes of sessions whose full daily bar is not stored yet. A deployment that
/// learns a session's close before its open, high, low and volume registers an implementation;
/// nothing is registered by default, and the latest-close answer keeps to the stored bars.
/// </summary>
public interface INewerCloseSource
{
    /// <summary>
    /// The settled close newer than the newest traded bar for each of <paramref name="listingIds"/>
    /// that has one, in the listing's quoted units. A listing without one is absent from the map.
    /// <paramref name="hold"/> is the session withheld from the current caller, or <c>null</c>: a
    /// close dated on or after it is left out, as a stored bar is.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, NewerClose>> GetNewerCloses(
        IReadOnlyCollection<Guid> listingIds,
        DailyBarHold hold,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// A session's settled close without its open, high, low and volume.
/// <paramref name="PreviousClose"/> is the close of the session before it, or <c>null</c> when the
/// two cannot be compared.
/// </summary>
public sealed record NewerClose(DateOnly Date, decimal Close, decimal? PreviousClose);
