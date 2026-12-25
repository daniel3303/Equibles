namespace Equibles.Sec.HostedService.Services;

public readonly record struct SuppressedCompanyTicker(Guid EquityIssuerId, string Ticker);
