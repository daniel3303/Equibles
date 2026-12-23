namespace Equibles.Prices.Mcp.Contracts;

/// <summary>
/// Optional as-traded daily closes for one exact listing. A deployment that records the close each
/// session traded at, before any later split or cash distribution adjustment, registers an
/// implementation; nothing is registered by default, and the daily price table keeps its columns.
/// </summary>
public interface IDailyRawCloseSource
{
    /// <summary>
    /// The verified as-traded close for each of <paramref name="dates"/> that has one, in the
    /// listing's quoted units. A date with no verified close is absent from the map; the caller
    /// reads only the dates it asked for.
    /// </summary>
    Task<IReadOnlyDictionary<DateOnly, decimal>> GetRawCloses(
        Guid listingId,
        IReadOnlyCollection<DateOnly> dates,
        CancellationToken cancellationToken = default
    );
}
