namespace Equibles.Sec.Repositories.Models;

/// <summary>A number the fails archive pairs with a reused symbol, and whose it is.</summary>
/// <param name="Closed">The closed company, when the number is proven to be its.</param>
public sealed record CompanySymbolNumber(
    string Cusip,
    DateOnly FirstSettledOn,
    DateOnly LastSettledOn,
    SymbolNumberHolder Holder,
    ClosedSymbolHolder Closed = null
)
{
    public bool Covers(DateOnly day) => day >= FirstSettledOn && day <= LastSettledOn;
}
