using Equibles.Integrations.Fred.Models;

namespace Equibles.Integrations.Fred.Contracts;

public interface IFredClient
{
    bool IsConfigured { get; }
    Task<FredSeriesRecord> GetSeriesMetadata(string seriesId);

    /// <summary>
    /// Reads the series' metadata only if FRED changed the series after
    /// <paramref name="ifModifiedSince"/>; null asks unconditionally.
    /// </summary>
    Task<FredSeriesModification> GetSeriesModification(
        string seriesId,
        DateTimeOffset? ifModifiedSince
    );
    Task<List<FredSeriesRecord>> SearchSeries(string searchText, int limit = 25);
    Task<List<FredObservationRecord>> GetObservations(
        string seriesId,
        DateOnly? startDate = null,
        DateOnly? endDate = null
    );
    Task<FredReleaseRecord> GetSeriesRelease(string seriesId);

    /// <summary>
    /// Reads a release's dates between <paramref name="realtimeStart"/> and
    /// <paramref name="realtimeEnd"/>. <paramref name="includeDatesWithNoData"/> adds the
    /// scheduled days without data, upcoming ones included; false returns realized dates only.
    /// </summary>
    Task<List<FredReleaseDateRecord>> GetReleaseDates(
        int releaseId,
        DateOnly? realtimeStart = null,
        DateOnly? realtimeEnd = null,
        bool includeDatesWithNoData = true
    );
}
