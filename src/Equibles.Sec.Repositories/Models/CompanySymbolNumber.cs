namespace Equibles.Sec.Repositories.Models;

/// <summary>A number the fails archive pairs with a reused symbol, and whose it is.</summary>
/// <param name="ClosedListingId">The closed listing, when the holder is a closed company.</param>
/// <param name="ClosedIssuerId">That listing's company.</param>
public sealed record CompanySymbolNumber(
    string Cusip,
    DateOnly FirstSettledOn,
    DateOnly LastSettledOn,
    SymbolNumberHolder Holder,
    Guid? ClosedListingId = null,
    Guid? ClosedIssuerId = null
)
{
    public bool Covers(DateOnly day) => day >= FirstSettledOn && day <= LastSettledOn;
}
