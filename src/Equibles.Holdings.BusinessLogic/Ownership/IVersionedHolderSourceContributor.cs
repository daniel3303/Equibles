using Equibles.Holdings.BusinessLogic.Ownership.Models;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// A lane with an exact version cheaper than its read: the version changes whenever a committed
/// write changes the rows <see cref="IHolderSourceContributor.Read"/> returns for the scope, and is
/// read before them. A lane without one is read on every request and its rows hashed instead. A
/// null version means the lane cannot vouch for one, and the list is then not cached.
/// </summary>
public interface IVersionedHolderSourceContributor : IHolderSourceContributor
{
    Task<string> ReadVersion(
        StockOwnershipScope scope,
        CancellationToken cancellationToken = default
    );
}
