using Equibles.CommonStocks.Data.Models;

namespace Equibles.Finra.HostedService.Models;

/// <summary>What the retired short-volume plan reads of one US listing, active or retired.</summary>
public sealed record RetiredShortVolumeListing(
    Guid Id,
    Guid EquityIssuerId,
    string Ticker,
    bool Active,
    DateOnly? ListedOn,
    DateOnly? DelistedOn
)
{
    public EquityListingReference Reference => new(Id, EquityIssuerId, Ticker);
}
