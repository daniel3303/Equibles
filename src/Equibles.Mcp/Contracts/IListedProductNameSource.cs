namespace Equibles.Mcp.Contracts;

/// <summary>
/// Optional source of the names of exchange-traded products. A fund's issuer is often a trust with many funds, so a board
/// that lists one fund's line cannot name it by its issuer. Nothing is registered by default: without a source those rows
/// show no name.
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
