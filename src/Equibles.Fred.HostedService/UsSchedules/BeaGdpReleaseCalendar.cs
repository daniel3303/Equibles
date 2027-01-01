namespace Equibles.Fred.HostedService.UsSchedules;

public sealed record BeaGdpReleaseCalendar(
    DateOnly EarliestEvent,
    IReadOnlyDictionary<DateOnly, BeaGdpRelease> Estimates
);
