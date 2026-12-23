namespace Equibles.Sec.HostedService.Models;

/// <summary>An issuer's main symbol and number, and every CIK it files under as stored.</summary>
public sealed record CusipHandoverIssuer(
    string MainTicker,
    string MainCusip,
    IReadOnlyList<string> Ciks
);
