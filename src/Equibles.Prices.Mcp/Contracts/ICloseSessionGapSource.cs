namespace Equibles.Prices.Mcp.Contracts;

/// <summary>Optional exchange calendar evidence for sessions with no verified close.</summary>
public interface ICloseSessionGapSource
{
    /// <summary>
    /// The latest missing session for each affected listing, keyed by listing ID. The session can
    /// be newer than the latest close or between it and the preceding close. The caller's hold
    /// excludes sessions dated on or after it.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, DateOnly>> GetMissingSessions(
        IReadOnlyCollection<LatestCloseSessions> listings,
        DailyBarHold hold,
        CancellationToken cancellationToken = default
    );
}

/// <summary>The available close dates of one exact venue listing.</summary>
public sealed record LatestCloseSessions(
    Guid ListingId,
    string MarketIdentifierCode,
    DateOnly Latest,
    DateOnly? Previous
);
