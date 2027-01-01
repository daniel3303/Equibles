namespace Equibles.Fred.HostedService.NewYorkFed;

internal sealed record NowcastVintage(
    DateOnly ForecastDate,
    DateOnly TargetQuarter,
    decimal Value,
    string EvidenceFingerprint
);
