namespace Equibles.Fred.HostedService;

// One dated value as a publisher other than FRED states it; a period it suppresses has no value.
public sealed record IndicatorPoint(DateOnly Date, decimal? Value);
