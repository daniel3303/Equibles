namespace Equibles.Sec.HostedService.Models;

/// <summary>
/// One walker cycle: notices read and stored, issuers linked, and whether history remains
/// (<paramref name="MoreQueued"/>) or EDGAR stopped the cycle (<paramref name="Stopped"/>).
/// </summary>
public sealed record MarketWideOfferingResult(
    int Documents,
    int Stored,
    int Linked,
    bool MoreQueued,
    bool Stopped
);
