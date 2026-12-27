using Equibles.Prices.Data.Prices;

namespace Equibles.Prices.Mcp.Contracts;

/// <summary>
/// Optional dated exchange calendars for the exact released close pairs requested. A missing
/// answer leaves only the catalog's regular week. This is separate from reporting a missing
/// close, which may concern a session later than the pair.
/// </summary>
public interface IVenueSessionCalendarSource
{
    Task<IReadOnlyDictionary<LatestCloseSessions, VenueSessionCalendar>> GetCalendars(
        IReadOnlyCollection<LatestCloseSessions> pairs,
        CancellationToken cancellationToken = default
    );
}
