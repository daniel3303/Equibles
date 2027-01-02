namespace Equibles.Mcp.Contracts;

/// <summary>
/// Optional source of verified names for exchange-traded products. A fund's issuer can be a trust with many funds, so
/// callers name each product by its own listing. Hosts without a source can use independent product evidence.
/// </summary>
public interface IListedProductNameSource
{
    /// <summary>
    /// The product name of each listing the source verified as an exchange-traded product, by listing ID. A listing it did
    /// not verify is left out, never named after its issuer.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> ResolveExchangeTraded(
        IReadOnlyCollection<Guid> listingIds,
        CancellationToken cancellationToken = default
    );
}
