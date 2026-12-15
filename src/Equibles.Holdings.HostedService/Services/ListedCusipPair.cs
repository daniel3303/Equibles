namespace Equibles.Holdings.HostedService.Services;

/// <summary>A CUSIP and the listed symbol a transfer would file it under.</summary>
public sealed record ListedCusipPair(string Cusip, string ListedTicker);
