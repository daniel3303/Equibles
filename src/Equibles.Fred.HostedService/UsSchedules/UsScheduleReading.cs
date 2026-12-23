namespace Equibles.Fred.HostedService.UsSchedules;

/// <summary>
/// One read of a publisher's schedule, keyed by FRED's numeric release id. SkippedTitles counts the
/// listed releases that map to none of ours.
/// </summary>
public sealed record UsScheduleReading(
    IReadOnlyDictionary<int, ReleaseScheduleStatement> Releases,
    int SkippedTitles
);
