namespace Equibles.Fred.HostedService.UsSchedules;

/// <summary>
/// One cycle's reads of the publishers beside FRED, keyed by FRED's numeric release id. A release
/// in UnreadReleases has an agency schedule that could not be read this cycle.
/// </summary>
public sealed record UsReleaseSchedules(
    IReadOnlyDictionary<int, ReleaseScheduleStatement> Agencies,
    IReadOnlySet<int> UnreadReleases,
    IReadOnlyDictionary<int, ReleaseScheduleStatement> BudgetOffice,
    IReadOnlyDictionary<DateOnly, BeaGdpRelease> GdpEstimates = null
);
