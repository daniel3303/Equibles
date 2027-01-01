namespace Equibles.CommonStocks.Repositories.Models;

/// <summary>
/// One US listing under a ticker and what is recorded of when it held it. <see cref="Renamed"/> says the listing had
/// another ticker before, so its history can be older than its hold on this one.
/// </summary>
public sealed record UsTickerHolder(
    Guid ListingId,
    Guid EquityIssuerId,
    bool Active,
    DateOnly? ListedOn,
    DateOnly? DelistedOn,
    DateOnly? SymbolStartsOn,
    bool Renamed
);
